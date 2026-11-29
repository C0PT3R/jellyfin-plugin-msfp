using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Msfp.Viewing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Msfp.Api;

/// <summary>
/// The paired servers' titles in this server's libraries, for Jellyfin
/// administrators only: where they go, how many there are, and what each
/// paired server provides.
/// </summary>
[ApiController]
[Route("Msfp/Paired")]
[Authorize(Policy = "RequiresElevation")]
[ApiExplorerSettings(IgnoreApi = true)]
public class PairedController : ControllerBase
{
    private readonly StandIns _standIns;

    public PairedController(StandIns standIns)
    {
        _standIns = standIns;
    }

    /// <summary>Where they go ("ready", "making", "removed") and their counts.</summary>
    [HttpGet]
    public IActionResult Status() => Ok(_standIns.Status);

    /// <summary>
    /// The libraries each kind can go into and the one chosen (empty: the
    /// first of that kind).
    /// </summary>
    [HttpGet("Libraries")]
    public IActionResult Libraries()
    {
        if (Plugin.Instance is not { } plugin)
        {
            return NotFound();
        }

        object Of(StandIns.Shelf shelf) => new
        {
            chosen = StandIns.ChosenFor(plugin, shelf),
            libraries = _standIns.LibrariesFor(shelf).Select(l => new { id = l.Id, name = l.Name }),
        };

        return Ok(new { films = Of(StandIns.Shelf.Films), series = Of(StandIns.Shelf.Series) });
    }

    /// <summary>The library each kind goes into: one of its kind's, or empty for the first. Then kept in step at once.</summary>
    [HttpPost("Libraries")]
    public async Task<IActionResult> ChooseLibraries([FromBody] LibraryChoice choice)
    {
        if (Plugin.Instance is not { } plugin)
        {
            return NotFound();
        }

        bool Valid(string? id, StandIns.Shelf shelf) =>
            string.IsNullOrEmpty(id) || _standIns.LibrariesFor(shelf).Any(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase));
        if (!Valid(choice.Films, StandIns.Shelf.Films) || !Valid(choice.Series, StandIns.Shelf.Series))
        {
            return BadRequest("Not a library of that kind.");
        }

        // Saved without Jellyfin's configuration event: federation's own
        // settings are untouched, and the engine isn't opened again for this.
        plugin.Configuration.PeersFilmsLibrary = choice.Films ?? string.Empty;
        plugin.Configuration.PeersSeriesLibrary = choice.Series ?? string.Empty;
        plugin.SaveConfiguration();

        // The plugin's own lifetime, not the request's: a move cut off by a
        // closed page or a proxy's timeout would leave titles half moved.
        await _standIns.KeepAsync(CancellationToken.None).ConfigureAwait(false);
        return Ok(_standIns.Status);
    }

    /// <summary>What each paired server provides here.</summary>
    [HttpGet("Titles")]
    public async Task<IActionResult> Titles(CancellationToken ct) => Ok(await _standIns.TitlesAsync(ct).ConfigureAwait(false));

    /// <summary>Makes the libraries again that their owner removed, and fills them.</summary>
    [HttpPost("MakeAgain")]
    public async Task<IActionResult> MakeAgain()
    {
        await _standIns.MakeAgainAsync(CancellationToken.None).ConfigureAwait(false);
        return Ok(_standIns.Status);
    }

    /// <summary>Keeps the titles in step now, rather than in the next hour.</summary>
    [HttpPost("Keep")]
    public async Task<IActionResult> Keep()
    {
        await _standIns.KeepAsync(CancellationToken.None).ConfigureAwait(false);
        return Ok(_standIns.Status);
    }
}

/// <summary>The libraries chosen on the page, by their Jellyfin item IDs (empty: the first of that kind).</summary>
public sealed class LibraryChoice
{
    public string? Films { get; set; }

    public string? Series { get; set; }
}
