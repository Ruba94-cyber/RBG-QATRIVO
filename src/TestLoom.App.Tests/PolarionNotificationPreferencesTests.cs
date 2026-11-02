using TestLoom.App.Services;

namespace TestLoom.App.Tests;

public sealed class PolarionNotificationPreferencesTests
{
    [Fact]
    public void OnlySubscribedVehicleOrRangeReceivesEvents()
    {
        var settings = new PolarionNotificationPreferences
        {
            Gamme = new() { "Dalia" }, Veicoli = new() { "Alpha MY26" }
        };
        var catalogue = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Dalia MY24"] = "Dalia", ["Dalia MY26"] = "Dalia",
            ["Alpha MY26"] = "Truck", ["Streetcar"] = "Bus"
        };
        Assert.True(settings.Matches(new[] { "Dalia MY24" }, catalogue));
        Assert.True(settings.Matches(new[] { "Alpha MY26" }, catalogue));
        Assert.False(settings.Matches(new[] { "Streetcar" }, catalogue));
        Assert.False(settings.Matches(Array.Empty<string>(), catalogue));
        settings.IncludiNonAssociati = true;
        Assert.True(settings.Matches(Array.Empty<string>(), catalogue));
    }

    [Fact]
    public void DefaultsToNoNotificationsAndNoUnassociatedEvents()
    {
        var preferences = new PolarionNotificationPreferences();
        Assert.Empty(preferences.Gamme);
        Assert.Empty(preferences.Veicoli);
        Assert.False(preferences.IncludiNonAssociati);
        Assert.False(preferences.Matches(new[] { "Dalia MY24" }, new Dictionary<string, string>()));
    }
}
