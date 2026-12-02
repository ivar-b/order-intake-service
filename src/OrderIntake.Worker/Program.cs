using Microsoft.EntityFrameworkCore;
using OrderIntake.Infrastructure;
using OrderIntake.Infrastructure.Persistence;
using OrderIntake.Worker;

var builder = Host.CreateApplicationBuilder(args);

var options = builder.Configuration.GetSection(IntakeOptions.Section).Get<IntakeOptions>() ?? new IntakeOptions();
// Relative paths in config are relative to the repository root (two levels above the project folder),
// so `dotnet run --project src/OrderIntake.Worker` works from anywhere.
var root = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", ".."));
options.CapacityConfigPath = Path.GetFullPath(options.CapacityConfigPath, root);
options.MessagesPath = Path.GetFullPath(options.MessagesPath, root);
options.DatabasePath = Path.GetFullPath(options.DatabasePath, root);
options.DecisionsPath = Path.GetFullPath(options.DecisionsPath, root);

if (options.ResetDatabaseOnStart && File.Exists(options.DecisionsPath))
{
    File.Delete(options.DecisionsPath);
}

builder.Services.AddOrderIntake(options);
builder.Services.AddHostedService<IntakeWorker>();

var host = builder.Build();

await DependencyInjection.InitializeDatabaseAsync(
    host.Services.GetRequiredService<IDbContextFactory<IntakeDbContext>>(), options.ResetDatabaseOnStart);

await host.RunAsync();
