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
            "Given spreadsheet column headers and representative sample rows, map each column to the target Vehicle schema.\n"
            "Rules:\n"
            "1. Return ONLY exact header strings present in the input `headers` list. Never rename, alter casing, or invent headers.\n"
            "2. Map each canonical scalar field (`make`, `model`, `variant`, `year`, `vin_or_stock_number`, `km_ran`, `fuel_type`, `transmission`, `asking_price`, `description`) to null if absent.\n"
            "3. Include EVERY header containing image, photo, or gallery URLs in `image_url_columns`.\n"
            "4. Place EVERY remaining unused input header in `unmapped_headers`.",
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
            raw_result = await chain.ainvoke(payload)
            return sanitize_mapping_result(raw_result, headers)
        except Exception as exc:
            last_exc = exc
            if attempt < 2:
                await asyncio.sleep(3.0 * (attempt + 1))

    assert last_exc is not None
    raise last_exc
