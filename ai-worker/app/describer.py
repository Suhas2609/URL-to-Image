import asyncio
import json
import os
from typing import Any, Callable, Dict, List
from langchain_core.prompts import ChatPromptTemplate
from langchain_core.runnables import Runnable

from app.schemas import (
    BatchGeneratedDescriptions,
    GeneratedDescriptionItem,
    VehicleDescriptionInput,
    VehicleDescriptionOutput,
)

MIN_EXISTING_PROSE_LENGTH = 40
DEFAULT_CONCURRENCY_LIMIT = 1
DEFAULT_REQUEST_INTERVAL_SECONDS = 12.0
BATCH_CHUNK_SIZE = 10

BATCH_DESCRIPTION_PROMPT = ChatPromptTemplate.from_messages(
    [
        (
            "system",
            "You are an automotive inventory copywriter writing clean showroom descriptions.\n"
            "Rules:\n"
            "1. Return one entry in `items` for EVERY vehicle in the input JSON array, preserving its exact `candidate_id`.\n"
            "2. For each vehicle, write 2 to 4 concise, factual, buyer-ready sentences.\n"
            "3. Ground EVERY claim strictly in that vehicle's provided specs and metadata.\n"
            "4. Never invent unstated features, accident history, service records, warranties, or URLs.\n"
            "5. Omit missing/null fields naturally instead of mentioning missing data.",
        ),
        (
            "human",
            "Vehicles JSON Array:\n{vehicles_json}",
        ),
    ]
)

DESCRIPTION_PROMPT = BATCH_DESCRIPTION_PROMPT


def get_description_concurrency_limit() -> int:
    raw = os.getenv("DESCRIPTION_CONCURRENCY_LIMIT", str(DEFAULT_CONCURRENCY_LIMIT)).strip()
    try:
        parsed = int(raw)
    except ValueError:
        return DEFAULT_CONCURRENCY_LIMIT
    return max(1, parsed)


def get_request_interval_seconds() -> float:
    raw = os.getenv("DESCRIPTION_REQUEST_INTERVAL_SECONDS", str(DEFAULT_REQUEST_INTERVAL_SECONDS)).strip()
    try:
        return max(0.0, float(raw))
    except ValueError:
        return DEFAULT_REQUEST_INTERVAL_SECONDS


def build_description_chain(llm: Any) -> Runnable:
    structured_llm = llm.with_structured_output(BatchGeneratedDescriptions, method="function_calling")
    return BATCH_DESCRIPTION_PROMPT | structured_llm


def build_prompt_payload(vehicle: VehicleDescriptionInput) -> Dict[str, Any]:
    return {
        "candidate_id": vehicle.candidate_id,
        "make": vehicle.make,
        "model": vehicle.model,
        "variant": vehicle.variant,
        "year": vehicle.year,
        "vin_or_stock_number": vehicle.vin_or_stock_number,
        "km_ran": vehicle.km_ran,
        "fuel_type": vehicle.fuel_type,
        "transmission": vehicle.transmission,
        "asking_price": vehicle.asking_price,
        "existing_description": vehicle.existing_description,
        "metadata": vehicle.metadata or {},
    }


def _should_skip_generation(existing_description: str | None) -> bool:
    if not existing_description:
        return False
    return len(existing_description.strip()) >= MIN_EXISTING_PROSE_LENGTH


async def _generate_chunk(
    chunk: List[VehicleDescriptionInput],
    chain: Runnable,
) -> Dict[str, VehicleDescriptionOutput]:
    payload = [build_prompt_payload(v) for v in chunk]
    try:
        raw = await chain.ainvoke(
            {"vehicles_json": json.dumps(payload, default=str, ensure_ascii=False)}
        )
        if isinstance(raw, BatchGeneratedDescriptions):
            parsed = raw
        elif isinstance(raw, dict):
            parsed = BatchGeneratedDescriptions.model_validate(raw)
        else:
            raise TypeError(f"Expected BatchGeneratedDescriptions or dict, got {type(raw).__name__}")

        by_id = {item.candidate_id: item.description.strip() for item in parsed.items if item.description.strip()}
        results: Dict[str, VehicleDescriptionOutput] = {}
        for v in chunk:
            desc = by_id.get(v.candidate_id)
            if desc:
                results[v.candidate_id] = VehicleDescriptionOutput(
                    candidate_id=v.candidate_id,
                    description=desc,
                    was_generated=True,
                    error=None,
                )
            else:
                results[v.candidate_id] = VehicleDescriptionOutput(
                    candidate_id=v.candidate_id,
                    description=(v.existing_description or "").strip(),
                    was_generated=False,
                    error="LLM omitted description for this vehicle.",
                )
        return results
    except Exception as exc:
        return {
            v.candidate_id: VehicleDescriptionOutput(
                candidate_id=v.candidate_id,
                description=(v.existing_description or "").strip(),
                was_generated=False,
                error=str(exc),
            )
            for v in chunk
        }


async def generate_descriptions_batch(
    vehicles: List[VehicleDescriptionInput],
    chain_factory: Callable[[], Runnable],
    concurrency_limit: int,
) -> List[VehicleDescriptionOutput]:
    if not vehicles:
        return []

    to_generate = [v for v in vehicles if not _should_skip_generation(v.existing_description)]
    generated_map: Dict[str, VehicleDescriptionOutput] = {}

    if to_generate:
        chain = chain_factory()
        interval = get_request_interval_seconds()
        chunks = [to_generate[i : i + BATCH_CHUNK_SIZE] for i in range(0, len(to_generate), BATCH_CHUNK_SIZE)]
        for idx, chunk in enumerate(chunks):
            if idx > 0 and interval > 0:
                await asyncio.sleep(interval)
            chunk_results = await _generate_chunk(chunk, chain)
            generated_map.update(chunk_results)

    outputs: List[VehicleDescriptionOutput] = []
    for v in vehicles:
        if _should_skip_generation(v.existing_description):
            outputs.append(
                VehicleDescriptionOutput(
                    candidate_id=v.candidate_id,
                    description=(v.existing_description or "").strip(),
                    was_generated=False,
                    error=None,
                )
            )
        else:
            outputs.append(generated_map[v.candidate_id])

    return outputs
