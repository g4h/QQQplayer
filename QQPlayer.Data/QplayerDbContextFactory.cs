using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace QQPlayer.Data;

/// <summary>Design-time factory for `dotnet ef` migrations tooling.</summary>
public sealed class QplayerDbContextFactory : IDesignTimeDbContextFactory<QplayerDbContext>
{
    public QplayerDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<QplayerDbContext>()
            .UseSqlite("Data Source=qplayer.design.db")
            .Options;
        return new QplayerDbContext(options);
    }
}
