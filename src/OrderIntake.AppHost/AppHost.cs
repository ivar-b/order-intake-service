// Single entry point for local development: starts the intake worker and the read API (with the
// Blazor board), wires them to the same SQLite file, and shows logs, traces and health in the
// Aspire dashboard.
//
//   dotnet run --project src/OrderIntake.AppHost
//
// Set "ResetOnStart": false in appsettings.json (or --ResetOnStart=false) to keep the previous
// database; the worker then redelivers every message and all of them come back as duplicates.

var builder = DistributedApplication.CreateBuilder(args);

var repoRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", ".."));
var outputDir = Path.Combine(repoRoot, "output");
var databasePath = Path.Combine(outputDir, "intake.db");
var decisionsPath = Path.Combine(outputDir, "decisions.jsonl");

// Reset here, before any resource starts, rather than in the worker: the API opens the same file,
// and deleting it from the worker while the API holds a connection would race.
if (!string.Equals(builder.Configuration["ResetOnStart"], "false", StringComparison.OrdinalIgnoreCase))
{
    foreach (var file in new[] { databasePath, databasePath + "-wal", databasePath + "-shm", decisionsPath,
                                 Path.Combine(outputDir, "outcomes.json") })
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"Could not reset {file}: {ex.Message} (is a previous run still open?)");
        }
    }
}

builder.AddProject<Projects.OrderIntake_Worker>("intake-worker")
    .WithEnvironment("Intake__DatabasePath", databasePath)
    .WithEnvironment("Intake__DecisionsPath", decisionsPath)
    .WithEnvironment("Intake__ResetDatabaseOnStart", "false");

builder.AddProject<Projects.OrderIntake_Api>("capacity-api")
    .WithEnvironment("Intake__DatabasePath", databasePath)
    .WithHttpHealthCheck("/health")
    .WithUrlForEndpoint("http", url => url.DisplayText = "Capacity board")
    .WithUrlForEndpoint("http", endpoint => new() { Url = "/stores/101/capacity/2026-11-23", DisplayText = "Capacity JSON (101, 11-23)" });

builder.Build().Run();
