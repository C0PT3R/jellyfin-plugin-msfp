using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Msfp;

namespace Jellyfin.Plugin.Msfp.Federation;

/// <summary>
/// The paired servers and groups the operator trusts for users with a
/// parental rating limit (decision of 2026-11-29): off by default, each
/// pairing and each group on its own. A paired server is trusted when its
/// pairing is, or when a group it is paired through is. Kept in the
/// plugin's data folder (trusted.json); what an untrusted server holds is
/// hidden from those users (<see cref="Viewing.Kids"/>).
/// </summary>
public sealed class Trusted
{
    private readonly ILogger<Trusted> _log;
    private readonly object _lock = new();
    private readonly string? _path;
    private Lists? _lists;

    public Trusted(ILogger<Trusted> log)
    {
        _log = log;
    }

    internal Trusted(ILogger<Trusted> log, string path)
    {
        _log = log;
        _path = path;
    }

    // The plugin's data folder, asked when first read (the plugin may not be made yet when this is).
    private string? FilePath => _path ?? (Plugin.Instance is { } p ? Path.Combine(p.DataFolderPath, "trusted.json") : null);

    /// <summary>Raised when a pairing or a group is trusted or no longer.</summary>
    public event EventHandler? Changed;

    /// <summary>Whether the operator trusts this pairing itself.</summary>
    public bool Peer(string peer)
    {
        lock (_lock)
        {
            return Read().Peers.Contains(peer);
        }
    }

    /// <summary>Whether the operator trusts this group.</summary>
    public bool Group(string group)
    {
        lock (_lock)
        {
            return Read().Groups.Contains(group);
        }
    }

    /// <summary>Whether a paired server is trusted: its pairing, or a group it is paired through.</summary>
    public bool Of(PeerView peer)
    {
        lock (_lock)
        {
            var l = Read();
            return l.Peers.Contains(peer.Id) || peer.Groups.Any(l.Groups.Contains);
        }
    }

    /// <summary>The paired servers of these that are trusted.</summary>
    public HashSet<string> Of(IEnumerable<PeerView> peers) =>
        peers.Where(Of).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);

    /// <summary>Trusts a pairing, or no longer.</summary>
    public void SetPeer(string peer, bool on) => Set(l => l.Peers, peer, on);

    /// <summary>Trusts a group, or no longer.</summary>
    public void SetGroup(string group, bool on) => Set(l => l.Groups, group, on);

    private void Set(Func<Lists, HashSet<string>> which, string id, bool on)
    {
        bool changed;
        lock (_lock)
        {
            var l = Read();
            var set = which(l);
            changed = on ? set.Add(id) : set.Remove(id);
            if (changed)
            {
                Save(l);
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private Lists Read()
    {
        if (_lists is not null)
        {
            return _lists;
        }

        if (FilePath is not { } path)
        {
            // No data folder yet: nothing trusted, and nothing kept that would hide the file.
            return new Lists();
        }

        _lists = new Lists();
        if (File.Exists(path))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(path));
                _lists.Peers.UnionWith(saved?.Peers ?? []);
                _lists.Groups.UnionWith(saved?.Groups ?? []);
            }
            catch (JsonException e)
            {
                // Nothing trusted: what a paired server holds stays hidden from limited users.
                _log.LogWarning(e, "MSFP: trusted.json couldn't be read; no paired server is trusted for users with a parental limit");
            }
        }

        return _lists;
    }

    private void Save(Lists l)
    {
        if (FilePath is not { } path)
        {
            return;
        }

        var saved = new Saved { Peers = l.Peers.Order(StringComparer.Ordinal).ToList(), Groups = l.Groups.Order(StringComparer.Ordinal).ToList() };
        File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(saved));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private sealed class Lists
    {
        public HashSet<string> Peers { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Groups { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Saved
    {
        public List<string> Peers { get; set; } = [];

        public List<string> Groups { get; set; } = [];
    }
}
