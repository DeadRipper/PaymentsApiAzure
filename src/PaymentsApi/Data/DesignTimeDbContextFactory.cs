using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace PaymentsApi.Data;

/// <summary>Used only by "dotnet ef" to generate migrations. It never connects to the database.</summary>
public class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<PaymentsDbContext>
{
    public PaymentsDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseSqlServer("Server=(local);Database=PaymentsDesignTime;Trusted_Connection=True;TrustServerCertificate=True")
            .Options;
        return new PaymentsDbContext(options);
    }
}
