import asyncio
import json
import pytest
from fastapi.testclient import TestClient
from langchain_core.runnables import RunnableLambda

from app.describer import build_description_chain
from app.llm import build_chat_llm
from app.main import app, get_description_chain_factory
from app.schemas import GeneratedDescriptionItem


class FakeStructuredDescriptionLLM:
    def __init__(self, fail_on_makes: set[str] | None = None, delay_seconds: float = 0.02):
        self.fail_on_makes = fail_on_makes or set()
        self.delay_seconds = delay_seconds
        self.calls: list[tuple[object, dict]] = []
        self.active = 0
        self.max_active = 0
        self.total_invocations = 0
        self.captured_prompts: list[str] = []

    def with_structured_output(self, schema, **kwargs):
        self.calls.append((schema, kwargs))

        async def _ainvoke(prompt_value):
            self.total_invocations += 1
            self.active += 1
            self.max_active = max(self.max_active, self.active)
            try:
                text_dump = str(prompt_value)
                self.captured_prompts.append(text_dump)
                await asyncio.sleep(self.delay_seconds)
                for bad_make in self.fail_on_makes:
                    if bad_make in text_dump:
                        raise RuntimeError(f"Simulated LLM failure for {bad_make}")
                return GeneratedDescriptionItem(
                    description="Well-maintained vehicle offered with verified specifications. Clean history and ready for inspection."
                )
            finally:
                self.active -= 1

        return RunnableLambda(lambda _: None, afunc=_ainvoke)


@pytest.fixture(autouse=True)
def _reset_overrides():
    app.dependency_overrides.clear()
    yield
    app.dependency_overrides.clear()


def test_generate_descriptions_enforces_bounded_concurrency(monkeypatch):
    monkeypatch.setenv("DESCRIPTION_CONCURRENCY_LIMIT", "3")
    fake_llm = FakeStructuredDescriptionLLM(delay_seconds=0.05)
    app.dependency_overrides[get_description_chain_factory] = lambda: (lambda: build_description_chain(fake_llm))

    vehicles = [
        {
            "candidate_id": f"cand-{i:02d}",
            "make": "Porsche",
            "model": "911",
            "variant": f"Carrera {i}",
            "year": 2024,
            "metadata": {"Color": "Silver"},
        }
        for i in range(10)
    ]

    client = TestClient(app)
    response = client.post("/generate-descriptions", json={"vehicles": vehicles})

    assert response.status_code == 200
    results = response.json()["results"]
    assert len(results) == 10
    assert all(r["was_generated"] is True for r in results)
    assert fake_llm.total_invocations == 10
    assert fake_llm.max_active <= 3
    assert fake_llm.max_active >= 2  # verifies actual concurrency happened

    # Confirm with_structured_output(GeneratedDescriptionItem, method="json_schema")
    assert fake_llm.calls[0][0] is GeneratedDescriptionItem
    assert fake_llm.calls[0][1].get("method") == "json_schema"


def test_generate_descriptions_skips_long_existing_prose_without_calling_llm():
    fake_llm = FakeStructuredDescriptionLLM()
    app.dependency_overrides[get_description_chain_factory] = lambda: (lambda: build_description_chain(fake_llm))

    long_prose = "Certified single-owner Porsche 911 Carrera kept in climate-controlled storage with full service book."
    assert len(long_prose) >= 40

    client = TestClient(app)
    response = client.post(
        "/generate-descriptions",
        json={
            "vehicles": [
                {
                    "candidate_id": "cand-existing",
                    "make": "Porsche",
                    "model": "911",
                    "existing_description": long_prose,
                    "image_urls": ["https://secret-cdn.example.com/must-be-ignored.jpg"],
                },
                {
                    "candidate_id": "cand-short",
                    "make": "BMW",
                    "model": "M3",
                    "existing_description": "Clean car",
                    "image_urls": ["https://secret-cdn.example.com/bmw-must-not-enter-prompt.jpg"],
                },
            ]
        },
    )

    assert response.status_code == 200
    results = response.json()["results"]
    assert results[0]["candidate_id"] == "cand-existing"
    assert results[0]["was_generated"] is False
    assert results[0]["description"] == long_prose
    assert results[0]["error"] is None

    assert results[1]["candidate_id"] == "cand-short"
    assert results[1]["was_generated"] is True
    assert fake_llm.total_invocations == 1

    # Ensure image_urls never entered the LLM prompt
    assert all("must-not-enter-prompt" not in p and "must-be-ignored" not in p for p in fake_llm.captured_prompts)


def test_generate_descriptions_isolates_per_item_exception():
    fake_llm = FakeStructuredDescriptionLLM(fail_on_makes={"FailingBrand"})
    app.dependency_overrides[get_description_chain_factory] = lambda: (lambda: build_description_chain(fake_llm))

    client = TestClient(app)
    response = client.post(
        "/generate-descriptions",
        json={
            "vehicles": [
                {
                    "candidate_id": "cand-ok",
                    "make": "Audi",
                    "model": "RS6",
                },
                {
                    "candidate_id": "cand-fail",
                    "make": "FailingBrand",
                    "model": "X1",
                    "existing_description": "Short fallback",
                },
            ]
        },
    )

    assert response.status_code == 200
    results = response.json()["results"]
    assert len(results) == 2

    assert results[0]["candidate_id"] == "cand-ok"
    assert results[0]["was_generated"] is True
    assert results[0]["error"] is None

    assert results[1]["candidate_id"] == "cand-fail"
    assert results[1]["was_generated"] is False
    assert results[1]["description"] == "Short fallback"
    assert "Simulated LLM failure" in results[1]["error"]


def test_build_chat_llm_supports_temperature_0_2(monkeypatch):
    captured = {}

    class DummyOpenAI:
        def __init__(self, **kwargs):
            captured.update(kwargs)

    monkeypatch.setenv("LLM_PROVIDER", "openai")
    monkeypatch.setenv("OPENAI_API_KEY", "test-key")
    monkeypatch.setattr("app.llm.ChatOpenAI", DummyOpenAI)

    build_chat_llm(temperature=0.2)
    assert captured["temperature"] == 0.2
