namespace OrderIntake.Domain.Configuration;

/// <summary>
/// Indexed, read-only view over <see cref="CapacityConfig"/> with time zones resolved once.
/// </summary>
public sealed class CapacityCatalog
{
    private readonly Dictionary<string, StoreConfig> _stores;
    private readonly Dictionary<string, CarrierConfig> _carriers;
    private readonly Dictionary<string, TimeZoneInfo> _timeZones;

    public CapacityCatalog(CapacityConfig config)
    {
        _stores = config.Stores.ToDictionary(s => s.StoreId, StringComparer.Ordinal);
        _carriers = config.Carriers.ToDictionary(c => c.CarrierCode, StringComparer.Ordinal);
        // IANA ids ("America/Detroit") resolve on Windows too via ICU; fail fast on bad config.
        _timeZones = config.Stores.ToDictionary(
            s => s.StoreId,
            s => TimeZoneInfo.FindSystemTimeZoneById(s.TimeZone),
            StringComparer.Ordinal);
    }

    public IEnumerable<StoreConfig> Stores => _stores.Values;

    public StoreConfig? FindStore(string storeId) => _stores.GetValueOrDefault(storeId);

    public CarrierConfig? FindCarrier(string carrierCode) => _carriers.GetValueOrDefault(carrierCode);

    public TimeZoneInfo GetTimeZone(string storeId) => _timeZones[storeId];
}
