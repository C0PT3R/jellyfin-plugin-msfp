using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Jellyfin.Plugin.Msfp.Viewing;

/// <summary>
/// Copies of the owner's own season images beside their series' files
/// (season03-poster.jpg from an artwork tool, say), in the plugin's data
/// folder, for a season the plugin shows there. Jellyfin saves a season's
/// image with no folder into its series' folder under that very name,
/// overwriting the owner's file (ImageSaver, FileMode.Create); the plugin
/// moves Jellyfin's file out (<see cref="StandIns"/>), then puts the owner's
/// back from here, as it was (its bytes and time). Each copy is kept with
/// the file's name, size and time; one whose file the owner removed goes.
/// </summary>
internal sealed class SeasonImages(string store)
{
    private readonly object _lock = new();

    private string IndexPath => Path.Combine(store, "index.json");

    /// <summary>
    /// Copies the owner's images of a season in its series' folder, those
    /// not copied yet or changed since: not those Jellyfin wrote for the
    /// plugin's season (<paramref name="jellyfins"/>, the season's images
    /// still there), nor one written within <see cref="Placement.JustWritten"/>
    /// (Jellyfin's, about to be moved). Copies whose file is gone go.
    /// </summary>
    public void Keep(string seriesFolder, int season, IReadOnlySet<string> jellyfins, DateTime nowUtc)
    {
        if (string.IsNullOrEmpty(seriesFolder) || !Directory.Exists(seriesFolder))
        {
            return;
        }

        var folder = Path.TrimEndingDirectorySeparator(seriesFolder);
        lock (_lock)
        {
            var index = Load();
            var changed = false;
            var present = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFiles(folder, "season*"))
            {
                var name = Path.GetFileName(path);
                if (!Placement.SeasonImageName(name, season))
                {
                    continue;
                }

                present.Add(name);
                var info = new FileInfo(path);
                if (jellyfins.Contains(path) || nowUtc - info.LastWriteTimeUtc <= Placement.JustWritten)
                {
                    continue;
                }

                var had = index.FirstOrDefault(k => k.Folder == folder && k.Name == name);
                if (had is not null && had.Size == info.Length && had.Modified == info.LastWriteTimeUtc && File.Exists(Path.Combine(store, had.Copy)))
                {
                    continue;
                }

                Directory.CreateDirectory(store);
                var copy = Guid.NewGuid().ToString("N") + Path.GetExtension(name).ToLowerInvariant();
                File.Copy(path, Path.Combine(store, copy));
                if (had is not null)
                {
                    Delete(had);
                    index.Remove(had);
                }

                index.Add(new Kept { Folder = folder, Name = name, Size = info.Length, Modified = info.LastWriteTimeUtc, Copy = copy });
                changed = true;
            }

            foreach (var gone in index.Where(k => k.Folder == folder && Placement.SeasonImageName(k.Name, season) && !present.Contains(k.Name)).ToList())
            {
                Delete(gone);
                index.Remove(gone);
                changed = true;
            }

            if (changed)
            {
                Save(index);
            }
        }
    }

    /// <summary>
    /// Puts the owner's file back where Jellyfin's was just moved from, as
    /// it was copied (its time too). False when there's no copy of it, or a
    /// file is there again.
    /// </summary>
    public bool Restore(string path)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(path) ?? string.Empty);
        var name = Path.GetFileName(path);
        lock (_lock)
        {
            var had = Load().FirstOrDefault(k => k.Folder == folder && k.Name == name);
            var copy = had is null ? null : Path.Combine(store, had.Copy);
            if (had is null || !File.Exists(copy) || File.Exists(path))
            {
                return false;
            }

            File.Copy(copy!, path);
            File.SetLastWriteTimeUtc(path, had.Modified);
            return true;
        }
    }

    private void Delete(Kept k)
    {
        try
        {
            File.Delete(Path.Combine(store, k.Copy));
        }
        catch (IOException)
        {
        }
    }

    private List<Kept> Load()
    {
        try
        {
            return File.Exists(IndexPath) ? JsonSerializer.Deserialize<List<Kept>>(File.ReadAllBytes(IndexPath)) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void Save(List<Kept> index)
    {
        Directory.CreateDirectory(store);
        var tmp = IndexPath + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(index));
        File.Move(tmp, IndexPath, true);
    }

    /// <summary>One copy: the file's folder, name, size and time, and the copy's name in the store.</summary>
    internal sealed class Kept
    {
        public string Folder { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public long Size { get; set; }

        public DateTime Modified { get; set; }

        public string Copy { get; set; } = string.Empty;
    }
}
