namespace Jellyfin.Plugin.SleepTimer.Tests;

/// <summary>
/// The configuration is loaded from XML and written by the dashboard's generic
/// plugin-configuration endpoint; neither validates it, so the model has to.
/// </summary>
public class PluginConfigurationTests
{
    [Theory]
    [InlineData(-5, 0)]
    [InlineData(0, 0)]
    [InlineData(60, 60)]
    [InlineData(300, 300)]
    [InlineData(9999, PluginConfiguration.MaxPopupGracePeriodSeconds)]
    public void Grace_period_is_clamped_to_the_supported_range(int stored, int expected)
    {
        var config = new PluginConfiguration { PopupGracePeriodSeconds = stored };

        Assert.Equal(expected, config.PopupGracePeriodSeconds);
    }

    [Fact]
    public void Defaults_are_unchanged()
    {
        var config = new PluginConfiguration();

        Assert.Equal(60, config.PopupGracePeriodSeconds);
        Assert.True(config.EnablePopup);
        Assert.False(config.EnableVolumeFade);
    }
}
