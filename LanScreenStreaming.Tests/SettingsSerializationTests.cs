using System.Text.Json;
using LanScreenStreaming.Core.Models;
using Xunit;

namespace LanScreenStreaming.Tests;

/// <summary>
/// Tests for settings data models serialization and default values.
/// </summary>
public class SettingsSerializationTests
{
    [Fact]
    public void AppSettings_DefaultValues_AreCorrect()
    {
        // Arrange & Act
        var settings = new AppSettings();

        // Assert
        Assert.Equal(ApplicationMode.Broadcast, settings.LastMode);
        Assert.NotNull(settings.Broadcast);
        Assert.NotNull(settings.Receive);
        Assert.NotNull(settings.Window);
        Assert.NotNull(settings.Logging);
    }

    [Fact]
    public void BroadcastSettings_DefaultValues_AreCorrect()
    {
        // Arrange & Act
        var settings = new BroadcastSettings();

        // Assert
        Assert.Equal(9876, settings.Port);
        Assert.Equal(5, settings.MaxClients);
        Assert.Equal(LanScreenStreaming.Core.Media.TransportMode.Rtp, settings.Transport);
        Assert.Equal(StreamingQualityPreset.Balanced, settings.QualityPreset);
        Assert.False(settings.RequirePin);
        Assert.NotNull(settings.Encoding);
        Assert.NotNull(settings.BlockedIpAddresses);
        Assert.Empty(settings.BlockedIpAddresses);
    }

    [Fact]
    public void EncodingSettings_DefaultValues_AreCorrect()
    {
        // Arrange & Act
        var settings = new EncodingSettings();

        // Assert
        Assert.Equal(5_000_000, settings.Bitrate);
        Assert.Equal(24, settings.Framerate);
        Assert.True(settings.UseHardwareEncoding);
        Assert.Null(settings.Width);
        Assert.Null(settings.Height);
    }

    [Fact]
    public void ReceiveSettings_DefaultValues_AreCorrect()
    {
        // Arrange & Act
        var settings = new ReceiveSettings();

        // Assert
        Assert.Equal(9876, settings.LastBroadcasterPort);
        Assert.True(settings.AutoReconnect);
        Assert.True(settings.UseHardwareDecoding);
        Assert.Null(settings.LastBroadcasterIp);
    }

    [Fact]
    public void WindowSettings_DefaultValues_AreCorrect()
    {
        // Arrange & Act
        var settings = new WindowSettings();

        // Assert
        Assert.Equal(100, settings.Left);
        Assert.Equal(100, settings.Top);
        Assert.Equal(1200, settings.Width);
        Assert.Equal(800, settings.Height);
        Assert.False(settings.Maximized);
    }

    [Fact]
    public void LogSettings_DefaultValues_AreCorrect()
    {
        // Arrange & Act
        var settings = new LogSettings();

        // Assert
        Assert.Equal(LogLevel.Information, settings.MinimumLevel);
        Assert.True(settings.EnableFileLogging);
        Assert.Equal(7, settings.RetainedFileDays);
    }

    [Fact]
    public void AppSettings_CanSerializeToJson()
    {
        // Arrange
        var settings = new AppSettings();

        // Act
        var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });

        // Assert
        Assert.NotNull(json);
        Assert.Contains("\"lastMode\"", json);
        Assert.Contains("\"broadcast\"", json);
        Assert.Contains("\"receive\"", json);
        Assert.Contains("\"window\"", json);
        Assert.Contains("\"logging\"", json);
    }

    [Fact]
    public void AppSettings_CanDeserializeFromJson()
    {
        // Arrange
        var json = @"{
            ""lastMode"": ""Receive"",
            ""broadcast"": {
                ""port"": 8888,
                ""maxClients"": 10,
                ""requirePin"": true,
                ""pin"": ""1234"",
                ""encoding"": {
                    ""bitrate"": 3000000,
                    ""framerate"": 60,
                    ""width"": 1920,
                    ""height"": 1080,
                    ""useHardwareEncoding"": false
                }
            },
            ""receive"": {
                ""lastBroadcasterIp"": ""192.168.1.100"",
                ""lastBroadcasterPort"": 8888,
                ""autoReconnect"": false,
                ""useHardwareDecoding"": false
            },
            ""window"": {
                ""left"": 200,
                ""top"": 150,
                ""width"": 1600,
                ""height"": 900,
                ""maximized"": true
            },
            ""logging"": {
                ""minimumLevel"": ""Debug"",
                ""enableFileLogging"": false,
                ""retainedFileDays"": 14
            }
        }";

        // Act
        var settings = JsonSerializer.Deserialize<AppSettings>(json);

        // Assert
        Assert.NotNull(settings);
        Assert.Equal(ApplicationMode.Receive, settings.LastMode);
        Assert.Equal(8888, settings.Broadcast.Port);
        Assert.Equal(10, settings.Broadcast.MaxClients);
        Assert.True(settings.Broadcast.RequirePin);
        Assert.Equal("1234", settings.Broadcast.Pin);
        Assert.Equal(3_000_000, settings.Broadcast.Encoding.Bitrate);
        Assert.Equal(60, settings.Broadcast.Encoding.Framerate);
        Assert.Equal(1920, settings.Broadcast.Encoding.Width);
        Assert.Equal(1080, settings.Broadcast.Encoding.Height);
        Assert.False(settings.Broadcast.Encoding.UseHardwareEncoding);
        Assert.Equal("192.168.1.100", settings.Receive.LastBroadcasterIp);
        Assert.Equal(8888, settings.Receive.LastBroadcasterPort);
        Assert.False(settings.Receive.AutoReconnect);
        Assert.False(settings.Receive.UseHardwareDecoding);
        Assert.Equal(200, settings.Window.Left);
        Assert.Equal(150, settings.Window.Top);
        Assert.Equal(1600, settings.Window.Width);
        Assert.Equal(900, settings.Window.Height);
        Assert.True(settings.Window.Maximized);
        Assert.Equal(LogLevel.Debug, settings.Logging.MinimumLevel);
        Assert.False(settings.Logging.EnableFileLogging);
        Assert.Equal(14, settings.Logging.RetainedFileDays);
    }

    [Fact]
    public void AppSettings_RoundTrip_PreservesValues()
    {
        // Arrange
        var original = new AppSettings
        {
            LastMode = ApplicationMode.Receive,
            Broadcast = new BroadcastSettings
            {
                Port = 7777,
                MaxClients = 15,
                RequirePin = true,
                Pin = "5678",
                NetworkInterfaceId = "eth0",
                MonitorDeviceName = "\\\\.\\DISPLAY1",
                Encoding = new EncodingSettings
                {
                    Bitrate = 10_000_000,
                    Framerate = 60,
                    Width = 2560,
                    Height = 1440,
                    UseHardwareEncoding = true
                },
                BlockedIpAddresses = new List<string> { "192.168.1.50", "192.168.1.51" }
            },
            Receive = new ReceiveSettings
            {
                LastBroadcasterIp = "192.168.1.200",
                LastBroadcasterPort = 7777,
                AutoReconnect = false,
                UseHardwareDecoding = false
            },
            Window = new WindowSettings
            {
                Left = 250,
                Top = 300,
                Width = 1920,
                Height = 1080,
                Maximized = true
            },
            Logging = new LogSettings
            {
                MinimumLevel = LogLevel.Verbose,
                EnableFileLogging = true,
                RetainedFileDays = 30
            }
        };

        // Act
        var json = JsonSerializer.Serialize(original);
        var deserialized = JsonSerializer.Deserialize<AppSettings>(json);

        // Assert
        Assert.NotNull(deserialized);
        Assert.Equal(original.LastMode, deserialized.LastMode);
        Assert.Equal(original.Broadcast.Port, deserialized.Broadcast.Port);
        Assert.Equal(original.Broadcast.MaxClients, deserialized.Broadcast.MaxClients);
        Assert.Equal(original.Broadcast.RequirePin, deserialized.Broadcast.RequirePin);
        Assert.Equal(original.Broadcast.Pin, deserialized.Broadcast.Pin);
        Assert.Equal(original.Broadcast.NetworkInterfaceId, deserialized.Broadcast.NetworkInterfaceId);
        Assert.Equal(original.Broadcast.MonitorDeviceName, deserialized.Broadcast.MonitorDeviceName);
        Assert.Equal(original.Broadcast.Encoding.Bitrate, deserialized.Broadcast.Encoding.Bitrate);
        Assert.Equal(original.Broadcast.Encoding.Framerate, deserialized.Broadcast.Encoding.Framerate);
        Assert.Equal(original.Broadcast.Encoding.Width, deserialized.Broadcast.Encoding.Width);
        Assert.Equal(original.Broadcast.Encoding.Height, deserialized.Broadcast.Encoding.Height);
        Assert.Equal(original.Broadcast.Encoding.UseHardwareEncoding, deserialized.Broadcast.Encoding.UseHardwareEncoding);
        Assert.Equal(original.Broadcast.BlockedIpAddresses.Count, deserialized.Broadcast.BlockedIpAddresses.Count);
        Assert.Equal(original.Receive.LastBroadcasterIp, deserialized.Receive.LastBroadcasterIp);
        Assert.Equal(original.Receive.LastBroadcasterPort, deserialized.Receive.LastBroadcasterPort);
        Assert.Equal(original.Window.Left, deserialized.Window.Left);
        Assert.Equal(original.Window.Top, deserialized.Window.Top);
        Assert.Equal(original.Window.Width, deserialized.Window.Width);
        Assert.Equal(original.Window.Height, deserialized.Window.Height);
        Assert.Equal(original.Window.Maximized, deserialized.Window.Maximized);
        Assert.Equal(original.Logging.MinimumLevel, deserialized.Logging.MinimumLevel);
        Assert.Equal(original.Logging.EnableFileLogging, deserialized.Logging.EnableFileLogging);
        Assert.Equal(original.Logging.RetainedFileDays, deserialized.Logging.RetainedFileDays);
    }
}
