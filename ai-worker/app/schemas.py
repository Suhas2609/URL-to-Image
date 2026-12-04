from decimal import Decimal
from typing import Dict, List, Optional, Union
from pydantic import BaseModel, ConfigDict, Field


class MapColumnsRequest(BaseModel):
    model_config = ConfigDict(populate_by_name=True)

    headers: List[str] = Field(
        ...,
        description="Exact column headers extracted from the spreadsheet.",
    )
    sample_rows: List[Dict[str, str]] = Field(
        default_factory=list,
        alias="sampleRows",
        description="Representative cleaned sample rows keyed by header name.",
    )


class ColumnMappingResult(BaseModel):
    make: Optional[str] = Field(
        default=None,
        description="Vehicle manufacturer/brand header (e.g., Make, Brand, OEM, Manufacturer).",
    )
    model: Optional[str] = Field(
        default=None,
        description="Vehicle model name header (e.g., Model, Car Name).",
    )
    variant: Optional[str] = Field(
        default=None,
        description="Trim/variant/edition header (e.g., Variant, Trim, Grade, Submodel).",
    )
    year: Optional[str] = Field(
        default=None,
        description="Manufacturing or registration year header (e.g., Year, Mfg Year, Model Year).",
    )
    vin_or_stock_number: Optional[str] = Field(
        default=None,
        description="VIN, chassis number, registration number, or dealer stock ID header.",
    )
    km_ran: Optional[str] = Field(
        default=None,
        description="Odometer reading, mileage, or kilometers driven header.",
    )
    fuel_type: Optional[str] = Field(
        default=None,
        description="Fuel type header (Petrol, Diesel, Electric, Hybrid, CNG, etc.).",
    )
    transmission: Optional[str] = Field(
        default=None,
        description="Transmission header (Automatic, Manual, AMT, CVT, DCT, etc.).",
    )
    asking_price: Optional[str] = Field(
        default=None,
        description="Price, cost, valuation, or reserve amount header.",
    )
    description: Optional[str] = Field(
        default=None,
        description="Existing prose summary or notes column header.",
    )
    image_url_columns: List[str] = Field(
        default_factory=list,
        description="All headers containing image URLs, photo links, or gallery URLs.",
    )
    unmapped_headers: List[str] = Field(
        default_factory=list,
        description="Remaining input headers not mapped to any field above.",
    )


class VehicleDescriptionInput(BaseModel):
    # Strictly ignore extra fields (such as image_urls if ever passed) so prompts never include URLs.
    model_config = ConfigDict(extra="ignore", populate_by_name=True)

    candidate_id: str = Field(..., description="Unique candidate correlation identifier within the batch.")
    make: Optional[str] = None
    model: Optional[str] = None
    variant: Optional[str] = None
    year: Optional[int] = None
    vin_or_stock_number: Optional[str] = None
    km_ran: Optional[Union[Decimal, float, int]] = None
    fuel_type: Optional[str] = None
    transmission: Optional[str] = None
    asking_price: Optional[Union[Decimal, float, int]] = None
    existing_description: Optional[str] = None
    metadata: Dict[str, str] = Field(default_factory=dict)


class GenerateDescriptionsRequest(BaseModel):
    vehicles: List[VehicleDescriptionInput] = Field(default_factory=list)


class GeneratedDescriptionItem(BaseModel):
    description: str = Field(
        ...,
        description="2 to 4 concise, factual, buyer-ready sentences grounded strictly in the provided vehicle specs and metadata. Never invent unstated features.",
    )


class VehicleDescriptionOutput(BaseModel):
    candidate_id: str
    description: str
    was_generated: bool
    error: Optional[str] = None


class GenerateDescriptionsResponse(BaseModel):
    results: List[VehicleDescriptionOutput] = Field(default_factory=list)

class BatchDescriptionItem(BaseModel):
    candidate_id: str = Field(..., description="Exact candidate_id from the input vehicle object.")
    description: str = Field(
        ...,
        description="2 to 4 concise, factual, buyer-ready sentences grounded strictly in the provided vehicle specs and metadata.",
    )


class BatchGeneratedDescriptions(BaseModel):
    items: List[BatchDescriptionItem] = Field(default_factory=list)
