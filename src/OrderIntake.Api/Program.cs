using System.Globalization;
using Microsoft.EntityFrameworkCore;
using OrderIntake.Infrastructure;
using OrderIntake.Infrastructure.Persistence;
using OrderIntake.Infrastructure.Queries;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults(); // OpenTelemetry + health checks (used by the Aspire AppHost)

var options = (builder.Configuration.GetSection(IntakeOptions.Section).Get<IntakeOptions>() ?? new IntakeOptions())
    .ResolvePaths(IntakeOptions.RepositoryRootFrom(builder.Environment.ContentRootPath));

// Read side only: the API shares the SQLite file with the intake worker (WAL lets reads run alongside writes).
builder.Services.AddIntakePersistence(options);
builder.Services.AddProblemDetails();
builder.Services.AddRazorComponents(); // Blazor static SSR for the /board page

var app = builder.Build();

await DependencyInjection.InitializeDatabaseAsync(
    app.Services.GetRequiredService<IDbContextFactory<IntakeDbContext>>(), reset: false);

app.MapDefaultEndpoints(); // /health and /alive (Development only)
app.UseExceptionHandler();
app.UseStatusCodePages();

app.MapGet("/stores/{storeId}/capacity/{date}", async (
        string storeId, string date, CapacityQueryService query, CancellationToken ct) =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var shipDate))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid date",
                detail: $"'{date}' is not a date in yyyy-MM-dd format.");
        }

        var view = await query.GetAsync(storeId, shipDate, ct);
        return view is null
            ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Store not found",
                detail: $"Store '{storeId}' is not configured.")
            : Results.Ok(view);
    })
    .WithName("GetStoreCapacity");

app.UseAntiforgery();
app.MapRazorComponents<OrderIntake.Api.Components.App>();

app.MapGet("/", () => Results.Redirect("/board"));

app.Run();

/// <summary>Exposed for WebApplicationFactory in integration tests.</summary>
public partial class Program;
