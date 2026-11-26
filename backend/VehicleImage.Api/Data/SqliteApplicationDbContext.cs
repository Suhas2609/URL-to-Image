using Microsoft.EntityFrameworkCore;

namespace VehicleImage.Api.Data;

public sealed class SqliteApplicationDbContext : ApplicationDbContext
{
    public SqliteApplicationDbContext(DbContextOptions<SqliteApplicationDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Ensure SQLite uses SQLite-native CURRENT_TIMESTAMP instead of SQL Server SYSUTCDATETIME()
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.GetDefaultValueSql() == "SYSUTCDATETIME()")
                {
                    property.SetDefaultValueSql("CURRENT_TIMESTAMP");
                }
            }
        }
    }
}
