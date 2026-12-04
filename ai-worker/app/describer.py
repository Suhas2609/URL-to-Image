import asyncio
import json
import os
from typing import Any, Callable, Dict, List
from langchain_core.prompts import ChatPromptTemplate
from langchain_core.runnables import Runnable

from app.schemas import (
    GeneratedDescriptionItem,
    VehicleDescriptionInput,
    VehicleDescriptionOutput,
)

MIN_EXISTING_PROSE_LENGTH = 40
DEFAULT_CONCURRENCY_LIMIT = 10

DESCRIPTION_PROMPT = ChatPromptTemplate.from_messages(
    [
        (
            "system",
            "You are an automotive inventory copywriter writing clean showroom descriptions.\n"
            "Rules:\n"
            "1. Write 2 to 4 concise, factual, buyer-ready sentences describing the vehicle.\n"
            "2. Ground EVERY claim strictly in the provided JSON vehicle specs and metadata.\n"
            "3. Never invent unstated features, accident history, service records, warranties, or URLs.\n"
            "4. Omit missing/null fields naturally instead of mentioning missing data.",
        ),
        (
            "human",
            "Vehicle Specifications & Metadata:\n{vehicle_spec_json}",
        ),
    ]
)


def get_description_concurrency_limit() -> int:
    raw = os.getenv("DESCRIPTION_CONCURRENCY_LIMIT", str(DEFAULT_CONCURRENCY_LIMIT)).strip()
    try:
        parsed = int(raw)
    except ValueError:
        return DEFAULT_CONCURRENCY_LIMIT
    return max(1, parsed)


def build_description_chain(llm: Any) -> Runnable:
    structured_llm = llm.with_structured_output(GeneratedDescriptionItem, method="json_schema")
    return DESCRIPTION_PROMPT | structured_llm


def build_prompt_payload(vehicle: VehicleDescriptionInput) -> Dict[str, Any]:
    """Explicit allowlist of text specs & metadata; strictly excludes any image URLs."""
    return {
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


async def _generate_single(
    vehicle: VehicleDescriptionInput,
    chain: Runnable,
    semaphore: asyncio.Semaphore,
) -> VehicleDescriptionOutput:
    fallback_text = (vehicle.existing_description or "").strip()

    try:
        async with semaphore:
            payload = build_prompt_payload(vehicle)
            raw = await chain.ainvoke(
                {"vehicle_spec_json": json.dumps(payload, default=str, ensure_ascii=False)}
            )

        if isinstance(raw, GeneratedDescriptionItem):
            generated_text = raw.description.strip()
        elif isinstance(raw, dict):
            item = GeneratedDescriptionItem.model_validate(raw)
            generated_text = item.description.strip()
        else:
            raise TypeError(f"Expected GeneratedDescriptionItem or dict, got {type(raw).__name__}")

        if not generated_text:
            raise ValueError("LLM returned an empty description.")

        return VehicleDescriptionOutput(
            candidate_id=vehicle.candidate_id,
            description=generated_text,
            was_generated=True,
            error=None,
        )
    except Exception as exc:
        return VehicleDescriptionOutput(
            candidate_id=vehicle.candidate_id,
            description=fallback_text,
            was_generated=False,
            error=str(exc),
        )


async def generate_descriptions_batch(
    vehicles: List[VehicleDescriptionInput],
    chain_factory: Callable[[], Runnable],
    concurrency_limit: int,
) -> List[VehicleDescriptionOutput]:
    if not vehicles:
        return []

    needs_llm = any(not _should_skip_generation(v.existing_description) for v in vehicles)
    chain = chain_factory() if needs_llm else None
    semaphore = asyncio.Semaphore(max(1, concurrency_limit))

    async def _run_item(vehicle: VehicleDescriptionInput) -> VehicleDescriptionOutput:
        if _should_skip_generation(vehicle.existing_description):
            return VehicleDescriptionOutput(
                candidate_id=vehicle.candidate_id,
                description=(vehicle.existing_description or "").strip(),
                was_generated=False,
                error=None,
            )

        assert chain is not None
        return await _generate_single(vehicle, chain, semaphore)

    tasks = [_run_item(v) for v in vehicles]
    raw_results = await asyncio.gather(*tasks, return_exceptions=True)

    outputs: List[VehicleDescriptionOutput] = []
    for vehicle, result in zip(vehicles, raw_results):
        if isinstance(result, BaseException):
            outputs.append(
                VehicleDescriptionOutput(
                    candidate_id=vehicle.candidate_id,
                    description=(vehicle.existing_description or "").strip(),
                    was_generated=False,
                    error=str(result),
                )
            )
        else:
            outputs.append(result)

    return outputs
