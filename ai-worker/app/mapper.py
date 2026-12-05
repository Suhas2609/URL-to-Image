import asyncio
import json
import re
from typing import Any, Dict, List
from langchain_core.prompts import ChatPromptTemplate
from langchain_core.runnables import Runnable

from app.schemas import ColumnMappingResult

SCALAR_FIELDS = (
    "make",
    "model",
    "variant",
    "year",
    "vin_or_stock_number",
    "km_ran",
    "fuel_type",
    "transmission",
    "asking_price",
    "description",
)

MAPPING_PROMPT = ChatPromptTemplate.from_messages(
    [
        (
            "system",
            "You are a deterministic automotive inventory schema mapper. "
            "Given spreadsheet column headers and representative sample rows, inspect BOTH the header names AND the sample cell values to map each column to the target Vehicle schema.\n"
            "Target Field Definitions:\n"
            "- `make`: Vehicle manufacturer or brand (e.g., BMW, Porsche, Audi, Toyota).\n"
            "- `model`: Core vehicle model line (e.g., M3, Taycan, X5, A4, 911).\n"
            "- `variant`: Trim level, submodel, edition, grade, or engine/drivetrain package that distinguishes configurations of a model (e.g., 'Competition xDrive 3.0L', 'GTS Sport Turismo EV', 'M50d Automatic 3.0L AWD', 'B9 2.0 TFSI Quattro S tronic', 'LXi', 'Sport'). Always map a column containing trim, package, edition, or engine/drivetrain spec descriptors to `variant` rather than leaving `variant` null.\n"
            "- `year`: Model or manufacturing year (4-digit integer).\n"
            "- `vin_or_stock_number`: Vehicle Identification Number (VIN), chassis number, or dealer stock/inventory ID.\n"
            "- `km_ran`: Odometer reading, mileage, or distance driven.\n"
            "- `fuel_type`: Energy/propulsion source (e.g., Petrol, Diesel, Electric, Hybrid, CNG).\n"
            "- `transmission`: Gearbox type (e.g., Automatic, Manual, DCT, CVT, S tronic).\n"
            "- `asking_price`: Listing, retail, or asking price.\n"
            "- `description`: Free-text seller notes, marketing summary, or condition overview.\n"
            "Rules:\n"
            "1. Return ONLY exact header strings present in the input `headers` list. Never rename, alter casing, or invent headers.\n"
            "2. Map each canonical scalar field to null ONLY if no column semantically represents that concept.\n"
            "3. Never map the same input header to more than one scalar field.\n"
            "4. Include EVERY header containing image, photo, or gallery URLs in `image_url_columns`.\n"
            "5. Place ONLY the remaining unused input headers (such as color, body style, or condition) in `unmapped_headers`.",
        ),
        (
            "human",
            "Headers:\n{headers_json}\n\nSample Rows:\n{sample_rows_json}",
        ),
    ]
)


def build_mapping_chain(llm: Any) -> Runnable:
    structured_llm = llm.with_structured_output(ColumnMappingResult, method="function_calling")
    return MAPPING_PROMPT | structured_llm


def sanitize_mapping_result(raw: Any, input_headers: List[str]) -> ColumnMappingResult:
    if isinstance(raw, ColumnMappingResult):
        candidate = raw
    elif isinstance(raw, dict):
        candidate = ColumnMappingResult.model_validate(raw)
    else:
        raise TypeError(f"Expected ColumnMappingResult or dict, got {type(raw).__name__}")

    valid_headers = set(input_headers)
    claimed_headers: set[str] = set()
    cleaned_data: Dict[str, Any] = {}

    for field_name in SCALAR_FIELDS:
        header_value = getattr(candidate, field_name)
        if isinstance(header_value, str) and header_value in valid_headers and header_value not in claimed_headers:
            cleaned_data[field_name] = header_value
            claimed_headers.add(header_value)
        else:
            cleaned_data[field_name] = None

    cleaned_image_cols: List[str] = []
    seen_image_cols: set[str] = set()
    for col in candidate.image_url_columns:
        if (
            isinstance(col, str)
            and col in valid_headers
            and col not in claimed_headers
            and col not in seen_image_cols
        ):
            cleaned_image_cols.append(col)
            seen_image_cols.add(col)
            claimed_headers.add(col)

    cleaned_unmapped: List[str] = []
    seen_unmapped: set[str] = set()
    for col in candidate.unmapped_headers:
        if (
            isinstance(col, str)
            and col in valid_headers
            and col not in claimed_headers
            and col not in seen_unmapped
        ):
            cleaned_unmapped.append(col)
            seen_unmapped.add(col)

    for col in input_headers:
        if col not in claimed_headers and col not in seen_unmapped:
            cleaned_unmapped.append(col)
            seen_unmapped.add(col)

    return ColumnMappingResult(
        **cleaned_data,
        image_url_columns=cleaned_image_cols,
        unmapped_headers=cleaned_unmapped,
    )


async def map_columns_with_chain(
    chain: Runnable,
    headers: List[str],
    sample_rows: List[Dict[str, str]],
) -> ColumnMappingResult:
    if not headers:
        return ColumnMappingResult()

    trimmed_samples = [
        {k: (v[:160] if isinstance(v, str) else v) for k, v in row.items()}
        for row in sample_rows[:5]
    ]
    payload = {
        "headers_json": json.dumps(headers, ensure_ascii=False),
        "sample_rows_json": json.dumps(trimmed_samples, ensure_ascii=False),
    }

    last_exc: Exception | None = None
    for attempt in range(3):
        try:
            raw_result = await chain.ainvoke(
                payload,
                config={
                    "run_name": "schema-column-mapping",
                    "tags": ["schema-mapper", "vehicle-image-system"],
                },
            )
            return sanitize_mapping_result(raw_result, headers)
        except Exception as exc:
            last_exc = exc
            if attempt < 2:
                await asyncio.sleep(3.0 * (attempt + 1))

    assert last_exc is not None
    raise last_exc
