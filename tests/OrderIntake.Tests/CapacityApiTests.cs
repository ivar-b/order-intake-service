using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace OrderIntake.Tests;

/// <summary>HTTP-level tests: the API reads the same SQLite file the intake processor wrote.</summary>
public class CapacityApiTests : IAsyncLifetime
{
    private IntakeFixture _fx = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _fx = await IntakeFixture.CreateAsync();
        await _fx.ProcessSampleMessagesAsync();

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Intake:DatabasePath", _fx.DatabasePath);
            b.UseSetting("Intake:CapacityConfigPath", TestData.DataPath("capacity-config.json"));
        });
        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        await _fx.DisposeAsync();
    }

    private async Task<JsonElement> GetJsonAsync(string url)
    {
        var response = await _client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    [Fact]
    public async Task Returns_resolved_capacity_committed_load_remaining_and_carrier_deadlines()
    {
        var body = await GetJsonAsync("/stores/101/capacity/2026-11-23");

        Assert.Equal("base", body.GetProperty("capacity").GetProperty("source").GetString());
        Assert.Equal(3, body.GetProperty("capacity").GetProperty("maxOrders").GetInt32());
        Assert.Equal(12, body.GetProperty("capacity").GetProperty("maxItems").GetInt32());
        Assert.Equal(3, body.GetProperty("committed").GetProperty("orders").GetInt32());
        Assert.Equal(10, body.GetProperty("committed").GetProperty("items").GetInt32());
        Assert.Equal(0, body.GetProperty("remaining").GetProperty("orders").GetInt32());
        Assert.Equal(2, body.GetProperty("remaining").GetProperty("items").GetInt32());

        var carriers = body.GetProperty("carriers").EnumerateArray().ToDictionary(c => c.GetProperty("carrierCode").GetString()!);
        Assert.Equal(["PARCEL", "LASTMILE"], carriers.Keys);

        // EST (UTC-5) on 2026-11-23.
        var parcel = carriers["PARCEL"];
        Assert.Equal("2026-11-23T11:00:00-05:00", parcel.GetProperty("orderCutoff").GetProperty("local").GetString());
        Assert.Equal("2026-11-23T16:00:00Z", parcel.GetProperty("orderCutoff").GetProperty("utc").GetString());
        Assert.Equal("2026-11-23T11:30:00-05:00", parcel.GetProperty("stagingDeadline").GetProperty("local").GetString());
        Assert.Equal("2026-11-23T16:30:00Z", parcel.GetProperty("stagingDeadline").GetProperty("utc").GetString());

        var lastMile = carriers["LASTMILE"];
        Assert.Equal("2026-11-23T14:00:00-05:00", lastMile.GetProperty("orderCutoff").GetProperty("local").GetString());
        Assert.Equal("2026-11-23T15:30:00-05:00", lastMile.GetProperty("stagingDeadline").GetProperty("local").GetString());
    }

    [Fact]
    public async Task Local_offset_follows_DST()
    {
        var body = await GetJsonAsync("/stores/101/capacity/2026-10-30");
        var cutoff = body.GetProperty("carriers")[0].GetProperty("orderCutoff");

        Assert.Equal("2026-10-30T11:00:00-04:00", cutoff.GetProperty("local").GetString());
        Assert.Equal("2026-10-30T15:00:00Z", cutoff.GetProperty("utc").GetString());
    }

    [Theory]
    [InlineData("101", "2026-11-27", "override", 5, 20)]
    [InlineData("245", "2026-11-24", "shutOff", 0, 0)]
    [InlineData("245", "2026-11-30", "base", 4, 10)]
    public async Task Reports_where_capacity_came_from(string store, string date, string source, int orders, int items)
    {
        var capacity = (await GetJsonAsync($"/stores/{store}/capacity/{date}")).GetProperty("capacity");

        Assert.Equal(source, capacity.GetProperty("source").GetString());
        Assert.Equal(orders, capacity.GetProperty("maxOrders").GetInt32());
        Assert.Equal(items, capacity.GetProperty("maxItems").GetInt32());
    }

    [Fact]
    public async Task Flags_carrier_blackout()
    {
        var parcel = (await GetJsonAsync("/stores/101/capacity/2026-11-26")).GetProperty("carriers")[0];

        Assert.True(parcel.GetProperty("blackout").GetBoolean());
        Assert.False(parcel.GetProperty("available").GetBoolean());
    }

    [Fact]
    public async Task Board_page_shows_committed_against_capacity()
    {
        var response = await _client.GetAsync("/board?store=101&from=2026-11-23&days=5");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("3 / 3", html);       // 11-23 orders: full
        Assert.Contains("10 / 12", html);     // 11-23 items
        Assert.Contains("15 / 20", html);     // 11-27 Black Friday override
        Assert.Contains("PARCEL blackout", html.Replace("\n", " ").Replace("  ", " ")); // 11-26
        Assert.Contains("PARCEL 11:00 (staging 11:30)", html);
    }

    [Fact]
    public async Task Board_page_reports_unknown_store()
    {
        var html = await _client.GetStringAsync("/board?store=999");

        Assert.Contains("Store &#x27;999&#x27; is not configured.", html);
    }

    [Theory]
    [InlineData("/stores/999/capacity/2026-11-23", HttpStatusCode.NotFound)]
    [InlineData("/stores/101/capacity/23-11-2026", HttpStatusCode.BadRequest)]
    [InlineData("/stores/101/capacity/2026-02-30", HttpStatusCode.BadRequest)]
    public async Task Rejects_unknown_store_and_bad_dates_with_problem_details(string url, HttpStatusCode expected)
    {
        var response = await _client.GetAsync(url);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }
}
