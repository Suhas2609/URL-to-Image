namespace VehicleImage.Api.Entities;

public class Vehicle
{
    public Guid Id { get; set; }
    public required string Make { get; set; }
    public required string Model { get; set; }
    public string? Variant { get; set; }
    public int Year { get; set; }
    public string? VinOrStockNumber { get; set; }
    public int? KmRan { get; set; }
    public string? FuelType { get; set; }
    public string? Transmission { get; set; }
    public decimal? AskingPrice { get; set; }
    public string? Description { get; set; }
    public string? MetadataJson { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public ICollection<VehicleImage> Images { get; set; } = new List<VehicleImage>();
}