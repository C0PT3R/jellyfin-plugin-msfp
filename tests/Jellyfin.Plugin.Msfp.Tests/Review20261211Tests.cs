using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Msfp.Configuration;
using Jellyfin.Plugin.Msfp.Federation;
using Jellyfin.Plugin.Msfp.Identification;
using Xunit;

namespace Jellyfin.Plugin.Msfp.Tests;

/// <summary>The fixes of the 2026-12-11 review.</summary>
public class Review20261211Tests
{
    // ---- Saving a setting opens the engine again only for its own ----

    [Fact]
    public void SettingsTheEngineDoesntUseLeaveItOpen()
    {
        var before = new PluginConfiguration { Address = "https://media.example.org", ServerName = "Home" };
        var after = new PluginConfiguration
        {
            Address = "https://media.example.org/",
            ServerName = " Home ",
            TranscodesAtOnce = 5,
            BurnSubtitles = true,
            PeersThemes = true,
            PeersConvert = true,
            TmdbKey = "k",
            PeersFilmsLibrary = "abc",
            PeersSeriesLibrary = "def",
        };
        Assert.Equal(EngineHost.SettingsKey(before), EngineHost.SettingsKey(after));
    }

    [Theory]
    [InlineData("address")]
    [InlineData("name")]
    [InlineData("pins")]
    [InlineData("loopback")]
    [InlineData("discovery")]
    public void EachOfTheEnginesSettingsOpensItAgain(string changed)
    {
        var before = new PluginConfiguration { Address = "https://media.example.org", ServerName = "Home" };
        var after = new PluginConfiguration { Address = "https://media.example.org", ServerName = "Home" };
        switch (changed)
        {
            case "address": after.Address = "https://other.example.org"; break;
            case "name": after.ServerName = "Cabin"; break;
            case "pins": after.CertificatePins = "AAAA"; break;
            case "loopback": after.AllowLoopback = true; break;
            case "discovery": after.Discovery = true; break;
        }

        Assert.NotEqual(EngineHost.SettingsKey(before), EngineHost.SettingsKey(after));
    }

    // ---- The owner's choices outlive a library no longer offered ----

    [Fact]
    public void ChoicesOfItemsStillInJellyfinAreKept()
    {
        var ids = new Identities(null);
        var chosen = Guid.NewGuid();
        var matched = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        var offered = Guid.NewGuid();
        ids.Put(chosen, new TitleIdentity { Kind = "movie", Tmdb = "603", Chosen = "604" }, chosen: true);
        ids.Put(matched, new TitleIdentity { Kind = "movie", Tmdb = "605", Sure = true });
        ids.Put(deleted, new TitleIdentity { Kind = "movie", Tmdb = "606", Chosen = "607" }, chosen: true);
        ids.Put(offered, new TitleIdentity { Kind = "movie", Tmdb = "608", Sure = true });

        // Nothing offered now but `offered`; Jellyfin no longer has `deleted`.
        ids.KeepOnly(new HashSet<string> { offered.ToString("N") }, k => k != deleted.ToString("N"));

        Assert.Equal("604", ids.Of(chosen)?.Chosen);
        Assert.Null(ids.Of(matched));
        Assert.Null(ids.Of(deleted));
        Assert.NotNull(ids.Of(offered));
    }
}
