using System.Text.Json;
using VehicleImage.Api.Models;
using VehicleImage.Api.Services;

namespace VehicleImage.UnitTests;

public class VehicleRowGrouperServiceTests
{
    private readonly VehicleRowGrouperService _grouper = new();

    [Fact]
    public void GroupRows_ByVinOrStockNumber_CollapsesThreeRowsIntoOneVehicleWithThreeImageUrls()
    {
        var mapping = new ColumnMappingResult
        {
            Make = "Make",
            Model = "Model",
            Variant = "Variant",
            Year = "Year",
            VinOrStockNumber = "VIN",
            KmRan = "Odometer",
            FuelType = "Fuel",
            Transmission = "Gearbox",
            AskingPrice = "Asking Price",
            Description = "Notes",
            ImageUrlColumns = ["Photo"],
            UnmappedHeaders = ["Color", "RC Status", "Insurance"]
        };

        var workbook = new CleanedWorkbookDto(
            SourceName: "dealer.xlsx",
            WorksheetName: "Inventory",
            Headers: ["Make", "Model", "Variant", "Year", "VIN", "Odometer", "Fuel", "Gearbox", "Asking Price", "Notes", "Photo", "Color", "RC Status", "Insurance"],
            TotalDataRows: 3,
            AllCleanedRows:
            [
                new()
                {
                    ["Make"] = "Porsche", ["Model"] = "911", ["Variant"] = "Carrera", ["Year"] = "2024",
                    ["VIN"] = "WP0AA2A99RS0001", ["Odometer"] = "4,500 kms", ["Fuel"] = "Petrol", ["Gearbox"] = "PDK Automatic",
                    ["Asking Price"] = "₹1,65,00,000", ["Notes"] = "Single owner",
                    ["Photo"] = "https://cdn.example.com/1.jpg",
                    ["Color"] = "Guards Red", ["RC Status"] = "Active", ["Insurance"] = "Comprehensive"
                },
                new()
                {
                    ["Make"] = "Porsche", ["Model"] = "911", ["Variant"] = "Carrera", ["Year"] = "2024",
                    ["VIN"] = " wp0aa2a99rs0001 ", ["Odometer"] = "", ["Fuel"] = "", ["Gearbox"] = "",
                    ["Asking Price"] = "", ["Notes"] = "",
                    ["Photo"] = "https://cdn.example.com/2.jpg",
                    ["Color"] = "", ["RC Status"] = "", ["Insurance"] = ""
                },
                new()
                {
                    ["Make"] = "Porsche", ["Model"] = "911", ["Variant"] = "Carrera", ["Year"] = "2024",
                    ["VIN"] = "WP0AA2A99RS0001", ["Odometer"] = "", ["Fuel"] = "", ["Gearbox"] = "",
                    ["Asking Price"] = "", ["Notes"] = "",
                    ["Photo"] = "https://cdn.example.com/3.jpg",
                    ["Color"] = "", ["RC Status"] = "", ["Insurance"] = ""
                }
            ],
            SampleRows: []);

        List<MappedVehicleCandidate> vehicles = _grouper.GroupRows(workbook, mapping);

        MappedVehicleCandidate vehicle = Assert.Single(vehicles);
        Assert.Equal("Ready", vehicle.ValidationStatus);
        Assert.Empty(vehicle.MissingFields);
        Assert.Equal("Porsche", vehicle.Make);
        Assert.Equal(2024, vehicle.Year);
        Assert.Equal(4500, vehicle.KmRan);
        Assert.Equal(16500000m, vehicle.AskingPrice);
        Assert.Equal(
            ["https://cdn.example.com/1.jpg", "https://cdn.example.com/2.jpg", "https://cdn.example.com/3.jpg"],
            vehicle.ImageUrls);

        Assert.Equal("Guards Red", vehicle.Metadata["Color"]);
        Assert.Equal("Active", vehicle.Metadata["RC Status"]);
        Assert.Equal("Comprehensive", vehicle.Metadata["Insurance"]);

        var parsedMeta = JsonSerializer.Deserialize<Dictionary<string, string>>(vehicle.MetadataJson);
        Assert.NotNull(parsedMeta);
        Assert.Equal("Guards Red", parsedMeta["Color"]);
        Assert.Equal("Active", parsedMeta["RC Status"]);
        Assert.Equal("Comprehensive", parsedMeta["Insurance"]);
    }

    [Fact]
    public void GroupRows_SparseFillDownRowsWithoutVin_GroupByCompositeIdentity()
    {
        var mapping = new ColumnMappingResult
        {
            Make = "Make",
            Model = "Model",
            Variant = "Variant",
            Year = "Year",
            ImageUrlColumns = ["ImageUrl"]
        };

        var workbook = new CleanedWorkbookDto(
            SourceName: "sparse.xlsx",
            WorksheetName: "Sheet1",
            Headers: ["Make", "Model", "Variant", "Year", "ImageUrl"],
            TotalDataRows: 4,
            AllCleanedRows:
            [
                new() { ["Make"] = "BMW", ["Model"] = "M3", ["Variant"] = "Competition", ["Year"] = "2025", ["ImageUrl"] = "https://a.com/1.jpg" },
                new() { ["Make"] = "", ["Model"] = "", ["Variant"] = "", ["Year"] = "", ["ImageUrl"] = "https://a.com/2.jpg" },
                new() { ["Make"] = "", ["Model"] = "", ["Variant"] = "", ["Year"] = "", ["ImageUrl"] = "https://a.com/3.jpg" },
                new() { ["Make"] = "bmw", ["Model"] = "m3", ["Variant"] = "competition", ["Year"] = "2025", ["ImageUrl"] = "https://a.com/2.jpg" }
            ],
            SampleRows: []);

        List<MappedVehicleCandidate> vehicles = _grouper.GroupRows(workbook, mapping);

        MappedVehicleCandidate vehicle = Assert.Single(vehicles);
        Assert.Equal("Ready", vehicle.ValidationStatus);
        Assert.Equal(["https://a.com/1.jpg", "https://a.com/2.jpg", "https://a.com/3.jpg"], vehicle.ImageUrls);
    }

    [Fact]
    public void GroupRows_SingleCellMultiUrlSplitting_PreservesQueryCommasAndDeduplicates()
    {
        var mapping = new ColumnMappingResult
        {
            Make = "Make",
            Model = "Model",
            Variant = "Variant",
            Year = "Year",
            ImageUrlColumns = ["Gallery", "Extra Photo"]
        };

        var workbook = new CleanedWorkbookDto(
            SourceName: "multi-url.xlsx",
            WorksheetName: "Sheet1",
            Headers: ["Make", "Model", "Variant", "Year", "Gallery", "Extra Photo"],
            TotalDataRows: 1,
            AllCleanedRows:
            [
                new()
                {
                    ["Make"] = "Audi",
                    ["Model"] = "RS6",
                    ["Variant"] = "Avant",
                    ["Year"] = "2025",
                    ["Gallery"] = "https://a.com/1.jpg?fmt=w_800,h_600, https://a.com/2.jpg;https://a.com/3.jpg|http://a.com/4.jpg\nhttps://a.com/2.jpg",
                    ["Extra Photo"] = "https://a.com/5.webp"
                }
            ],
            SampleRows: []);

        List<MappedVehicleCandidate> vehicles = _grouper.GroupRows(workbook, mapping);
        MappedVehicleCandidate vehicle = Assert.Single(vehicles);

        Assert.Equal(
            [
                "https://a.com/1.jpg?fmt=w_800,h_600",
                "https://a.com/2.jpg",
                "https://a.com/3.jpg",
                "http://a.com/4.jpg",
                "https://a.com/5.webp"
            ],
            vehicle.ImageUrls);
    }

    [Fact]
    public void GroupRows_MissingVariantOrInvalidYear_QuarantinesAsNeedsAttention()
    {
        var mapping = new ColumnMappingResult
        {
            Make = "Make",
            Model = "Model",
            Variant = "Variant",
            Year = "Year",
            AskingPrice = "Price",
            KmRan = "Mileage",
            ImageUrlColumns = ["ImageUrl"]
        };

        var workbook = new CleanedWorkbookDto(
            SourceName: "quarantine.xlsx",
            WorksheetName: "Sheet1",
            Headers: ["Make", "Model", "Variant", "Year", "Price", "Mileage", "ImageUrl"],
            TotalDataRows: 2,
            AllCleanedRows:
            [
                new()
                {
                    ["Make"] = "Toyota", ["Model"] = "Fortuner", ["Variant"] = "", ["Year"] = "2024",
                    ["Price"] = "Rs. 42,50,000", ["Mileage"] = "18000 km", ["ImageUrl"] = "https://a.com/fortuner.jpg"
                },
                new()
                {
                    ["Make"] = "Honda", ["Model"] = "Civic", ["Variant"] = "ZX", ["Year"] = "1885",
                    ["Price"] = "$12,500.50", ["Mileage"] = "85,000 kms", ["ImageUrl"] = "https://a.com/civic.jpg"
                }
            ],
            SampleRows: []);

        List<MappedVehicleCandidate> vehicles = _grouper.GroupRows(workbook, mapping);

        Assert.Equal(2, vehicles.Count);

        MappedVehicleCandidate toyota = vehicles[0];
        Assert.Equal("NeedsAttention", toyota.ValidationStatus);
        Assert.Equal(["Variant"], toyota.MissingFields);
        Assert.Equal(4250000m, toyota.AskingPrice);
        Assert.Equal(18000, toyota.KmRan);

        MappedVehicleCandidate honda = vehicles[1];
        Assert.Equal("NeedsAttention", honda.ValidationStatus);
        Assert.Equal(["Year"], honda.MissingFields);
        Assert.Equal(12500.50m, honda.AskingPrice);
        Assert.Equal(85000, honda.KmRan);
    }
}
