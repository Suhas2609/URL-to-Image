from dotenv import load_dotenv
load_dotenv()

from functools import lru_cache
from typing import Any, Callable
from fastapi import Depends, FastAPI, HTTPException
from langchain_core.runnables import Runnable

from app.describer import (
    build_description_chain,
    generate_descriptions_batch,
    get_description_concurrency_limit,
)
from app.llm import build_chat_llm
from app.mapper import build_mapping_chain, map_columns_with_chain
from app.schemas import (
    ColumnMappingResult,
    GenerateDescriptionsRequest,
    GenerateDescriptionsResponse,
    MapColumnsRequest,
)

app = FastAPI(
    title="Vehicle Image AI Schema Mapper & Describer",
    version="0.2.0",
    description="Phase 2 & 3 structured mapping and description microservice powered by FastAPI and LangChain.",
)


def get_llm(temperature: float = 0.0) -> Any:
    return build_chat_llm(temperature=temperature)


@lru_cache(maxsize=2)
def get_cached_mapping_chain() -> Runnable:
    llm = get_llm(temperature=0.0)
    return build_mapping_chain(llm)


@lru_cache(maxsize=2)
def get_cached_description_chain() -> Runnable:
    llm = get_llm(temperature=0.2)
    return build_description_chain(llm)


def get_mapping_chain_factory() -> Callable[[], Runnable]:
    return get_cached_mapping_chain


def get_description_chain_factory() -> Callable[[], Runnable]:
    return get_cached_description_chain


@app.get("/health")
def health() -> dict[str, str]:
    return {"status": "ok"}


@app.post("/map-columns", response_model=ColumnMappingResult)
async def map_columns(
    request: MapColumnsRequest,
    chain_factory: Callable[[], Runnable] = Depends(get_mapping_chain_factory),
) -> ColumnMappingResult:
    if not request.headers:
        return ColumnMappingResult()

    try:
        chain = chain_factory()
        return await map_columns_with_chain(chain, request.headers, request.sample_rows)
    except HTTPException:
        raise
    except Exception as exc:
        raise HTTPException(status_code=502, detail=f"LLM column mapping failed: {exc}") from exc


@app.post("/generate-descriptions", response_model=GenerateDescriptionsResponse)
async def generate_descriptions(
    request: GenerateDescriptionsRequest,
    chain_factory: Callable[[], Runnable] = Depends(get_description_chain_factory),
) -> GenerateDescriptionsResponse:
    if not request.vehicles:
        return GenerateDescriptionsResponse(results=[])

    concurrency_limit = get_description_concurrency_limit()
    try:
        results = await generate_descriptions_batch(
            request.vehicles,
            chain_factory=chain_factory,
            concurrency_limit=concurrency_limit,
        )
        return GenerateDescriptionsResponse(results=results)
    except HTTPException:
        raise
    except Exception as exc:
        raise HTTPException(status_code=502, detail=f"Description generation failed: {exc}") from exc