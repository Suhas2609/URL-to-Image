import pytest
from fastapi.testclient import TestClient
from langchain_core.runnables import RunnableLambda

from app.llm import build_chat_llm
from app.main import app, get_mapping_chain_factory
from app.mapper import build_mapping_chain, sanitize_mapping_result
from app.schemas import ColumnMappingResult


class RecordingMockLLM:
    def __init__(self, result: ColumnMappingResult):
        self.result = result
        self.calls: list[tuple[object, dict]] = []
        self.seen_prompt_values: list[object] = []

    def with_structured_output(self, schema, **kwargs):
        self.calls.append((schema, kwargs))

        def _invoke(prompt_value):
            self.seen_prompt_values.append(prompt_value)
            return self.result

        return RunnableLambda(_invoke)


@pytest.fixture(autouse=True)
def _reset_overrides():
    app.dependency_overrides.clear()
    yield
    app.dependency_overrides.clear()


def test_map_columns_uses_json_schema_structured_output_and_returns_valid_mapping():
    headers = [
        "Brand",
        "Car Name",
        "Trim",
        "Mfg Year",
        "Stock ID",
        "Odometer",
        "Fuel",
        "Gearbox",
        "Price",
        "Notes",
        "Front Photo",
        "Rear Photo",
        "Color",
        "RC Status",
    ]
    sample_rows = [
        {
            "Brand": "Porsche",
            "Car Name": "911",
            "Trim": "Carrera",
            "Mfg Year": "2024",
            "Stock ID": "VIN-911-01",
            "Odometer": "4500 km",
            "Fuel": "Petrol",
            "Gearbox": "PDK Automatic",
            "Price": "₹1,65,00,000",
            "Notes": "Single owner",
            "Front Photo": "https://cdn.example.com/1.jpg",
            "Rear Photo": "https://cdn.example.com/2.jpg",
            "Color": "Guards Red",
            "RC Status": "Active",
        }
    ]

    mock_result = ColumnMappingResult(
        make="Brand",
        model="Car Name",
        variant="Trim",
        year="Mfg Year",
        vin_or_stock_number="Stock ID",
        km_ran="Odometer",
        fuel_type="Fuel",
        transmission="Gearbox",
        asking_price="Price",
        description="Notes",
        image_url_columns=["Front Photo", "Rear Photo"],
        unmapped_headers=["Color", "RC Status"],
    )
    fake_llm = RecordingMockLLM(mock_result)
    app.dependency_overrides[get_mapping_chain_factory] = lambda: (lambda: build_mapping_chain(fake_llm))

    client = TestClient(app)
    response = client.post("/map-columns", json={"headers": headers, "sampleRows": sample_rows})

    assert response.status_code == 200
    payload = response.json()
    assert payload["make"] == "Brand"
    assert payload["vin_or_stock_number"] == "Stock ID"
    assert payload["image_url_columns"] == ["Front Photo", "Rear Photo"]
    assert payload["unmapped_headers"] == ["Color", "RC Status"]

    # Verify with_structured_output(ColumnMappingResult, method="json_schema")
    assert len(fake_llm.calls) == 1
    schema_arg, kwargs = fake_llm.calls[0]
    assert schema_arg is ColumnMappingResult
    assert kwargs.get("method") == "json_schema"


def test_map_columns_strips_hallucinated_headers_and_recovers_missed_unmapped_headers():
    headers = ["Make", "Model", "PhotoURL", "Color", "Insurance"]
    hallucinated_result = ColumnMappingResult(
        make="Make",
        model="Model",
        variant="HallucinatedTrim",
        year="NonExistentYear",
        vin_or_stock_number="FakeVIN",
        image_url_columns=["PhotoURL", "InventedGalleryColumn"],
        unmapped_headers=["Color", "HallucinatedExtra"],
    )

    cleaned = sanitize_mapping_result(hallucinated_result, headers)

    assert cleaned.make == "Make"
    assert cleaned.model == "Model"
    assert cleaned.variant is None
    assert cleaned.year is None
    assert cleaned.vin_or_stock_number is None
    assert cleaned.image_url_columns == ["PhotoURL"]
    # HallucinatedExtra removed; Insurance automatically preserved in unmapped_headers
    assert cleaned.unmapped_headers == ["Color", "Insurance"]


def test_map_columns_request_schema_validation_rejects_missing_headers():
    client = TestClient(app)
    response = client.post("/map-columns", json={"sampleRows": []})
    assert response.status_code == 422


def test_build_chat_llm_uses_temperature_zero(monkeypatch):
    captured = {}

    class DummyOpenAI:
        def __init__(self, **kwargs):
            captured.update(kwargs)

    monkeypatch.setenv("LLM_PROVIDER", "openai")
    monkeypatch.setenv("LLM_MODEL", "gpt-4o-mini")
    monkeypatch.setenv("OPENAI_API_KEY", "test-key")
    monkeypatch.setattr("app.llm.ChatOpenAI", DummyOpenAI)

    build_chat_llm()

    assert captured["temperature"] == 0
    assert captured["model"] == "gpt-4o-mini"


def test_mocked_langchain_runnable_dependency_override_filters_hallucinations():
    headers = ["OEM", "Vehicle", "Photo"]
    chain = RunnableLambda(
        lambda _: ColumnMappingResult(
            make="OEM",
            model="Vehicle",
            variant="FakeVariant",
            image_url_columns=["Photo", "GhostPhoto"],
            unmapped_headers=["PhantomHeader"],
        )
    )
    app.dependency_overrides[get_mapping_chain_factory] = lambda: (lambda: chain)

    client = TestClient(app)
    response = client.post("/map-columns", json={"headers": headers, "sampleRows": []})

    assert response.status_code == 200
    body = response.json()
    assert body["make"] == "OEM"
    assert body["model"] == "Vehicle"
    assert body["variant"] is None
    assert body["image_url_columns"] == ["Photo"]
    assert body["unmapped_headers"] == []


def test_build_chat_llm_defaults_to_google_gemini_3_5_flash_lite(monkeypatch):
    captured = {}

    class DummyGoogle:
        def __init__(self, **kwargs):
            captured.update(kwargs)

    monkeypatch.delenv("LLM_PROVIDER", raising=False)
    monkeypatch.delenv("LLM_MODEL", raising=False)
    monkeypatch.setenv("GOOGLE_API_KEY", "test-google-key")
    monkeypatch.setattr("app.llm.ChatGoogleGenerativeAI", DummyGoogle)

    build_chat_llm()

    assert captured["model"] == "gemini-3.5-flash-lite"
    assert captured["temperature"] == 0
    assert captured["google_api_key"] == "test-google-key"


def test_cached_mapping_chain_reuses_instance_across_calls(monkeypatch):
    from app import main as app_main

    build_count = 0

    class DummyLLM:
        def with_structured_output(self, schema, **kwargs):
            return RunnableLambda(lambda _: ColumnMappingResult())

    def fake_get_llm(temperature: float = 0.0):
        nonlocal build_count
        build_count += 1
        return DummyLLM()

    app_main.get_cached_mapping_chain.cache_clear()
    monkeypatch.setattr(app_main, "get_llm", fake_get_llm)

    try:
        factory = app_main.get_mapping_chain_factory()
        c1 = factory()
        c2 = factory()

        assert c1 is c2
        assert build_count == 1
    finally:
        app_main.get_cached_mapping_chain.cache_clear()
