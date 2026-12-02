using Microsoft.EntityFrameworkCore;
using OrderIntake.Infrastructure;
using OrderIntake.Infrastructure.Persistence;
using OrderIntake.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults(); // OpenTelemetry logs/traces/metrics to the Aspire dashboard when run from the AppHost

var options = (builder.Configuration.GetSection(IntakeOptions.Section).Get<IntakeOptions>() ?? new IntakeOptions())
    .ResolvePaths(IntakeOptions.RepositoryRootFrom(builder.Environment.ContentRootPath));

if (options.ResetDatabaseOnStart && File.Exists(options.DecisionsPath))
{
    File.Delete(options.DecisionsPath);
}

builder.Services.AddIntakeProcessing(options);
builder.Services.AddHostedService<IntakeWorker>();

var host = builder.Build();

await DependencyInjection.InitializeDatabaseAsync(
    host.Services.GetRequiredService<IDbContextFactory<IntakeDbContext>>(), options.ResetDatabaseOnStart);

await host.RunAsync();
