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
/// administrators only: the libraries they can go into, how many there
/// are, and what each paired server provides.
/// </summary>
[ApiController]
[Route("Msfp/Paired")]
[Authorize(Policy = "RequiresElevation")]
[ApiExplorerSettings(IgnoreApi = true)]
public class PairedController : ControllerBase
{
    private readonly StandIns _standIns;
    private readonly MediaBrowser.Controller.Library.IUserManager _users;

    public PairedController(StandIns standIns, MediaBrowser.Controller.Library.IUserManager users)
    {
        _standIns = standIns;
        _users = users;
    }

    /// <summary>How many titles there are, and each paired server's libraries waiting for a choice.</summary>
    [HttpGet]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        // Before the first pass since Jellyfin started (2 minutes): the
        // libraries waiting for a choice, worked out now.
        if (_standIns.Status.Kept == default)
        {
            await _standIns.KeepWaitingAsync(ct).ConfigureAwait(false);
        }

        return Ok(_standIns.Status);
    }

    /// <summary>
    /// The libraries titles can go into, by kind, in the drop-downs' order:
    /// the operator's own, then the plugin's; whether each can take titles
    /// (Jellyfin never makes an empty library); the setting of a title
    /// shown once or in each; the users who'd need access given to see a
    /// library made now.
    /// </summary>
    [HttpGet("Destinations")]
    public IActionResult Destinations()
    {
        var libraries = _standIns.DestinationLibraries();
        object Of(StandIns.Shelf shelf) => libraries.Where(d => d.Takes(shelf))
            .Select(d => new { id = d.Id, name = d.Name, ours = d.Ours, ready = d.Folder is not null || d.Ours });
        return Ok(new
        {
            films = Of(StandIns.Shelf.Films),
            series = Of(StandIns.Shelf.Series),
            once = Plugin.Instance?.Configuration.PeersTitlesOnce != false,
            limited = _users.GetUsers()
                .Where(u => !Jellyfin.Data.UserEntityExtensions.HasPermission(u, Jellyfin.Database.Implementations.Enums.PermissionKind.EnableAllFolders))
                .Select(u => u.Username).Order(StringComparer.CurrentCultureIgnoreCase).ToList(),
        });
    }

    /// <summary>Makes a library of the plugin's for a kind, named by the operator, at once.</summary>
    [HttpPost("Destinations/New")]
    public async Task<IActionResult> NewLibrary([FromBody] NewLibraryRequest request)
    {
        try
        {
            var d = await _standIns.NewLibraryAsync(request.Name ?? string.Empty, request.Kind == "series" ? StandIns.Shelf.Series : StandIns.Shelf.Films).ConfigureAwait(false);
            return Ok(new { id = d.Id, name = d.Name, ours = true, ready = true });
        }
        catch (ArgumentException e)
        {
            return BadRequest(new { error = e.Message });
        }
    }

    /// <summary>Shows a title held in several libraries going into different ones once, or in each; titles kept in step at once.</summary>
    [HttpPost("Once")]
    public IActionResult Once([FromBody] OnceRequest request)
    {
        if (Plugin.Instance is not { } plugin)
        {
            return NotFound();
        }

        // Saved without Jellyfin's configuration event: federation's own
        // settings are untouched.
        plugin.Configuration.PeersTitlesOnce = request.On;
        plugin.SaveConfiguration();
        _standIns.Now();
        return Ok(new { once = request.On });
    }

    /// <summary>What each paired server provides here.</summary>
    [HttpGet("Titles")]
    public async Task<IActionResult> Titles(CancellationToken ct) => Ok(await _standIns.TitlesAsync(ct).ConfigureAwait(false));

    /// <summary>Keeps the titles in step now, rather than in the next hour.</summary>
    [HttpPost("Keep")]
    public async Task<IActionResult> Keep()
    {
        await _standIns.KeepAsync(CancellationToken.None).ConfigureAwait(false);
        return Ok(_standIns.Status);
    }
}

/// <summary>A library of the plugin's to make: its name, and the kind it takes ("films" or "series").</summary>
public sealed class NewLibraryRequest
{
    public string? Name { get; set; }

    public string? Kind { get; set; }
}

/// <summary>The setting of a title shown once or in each library.</summary>
public sealed class OnceRequest
{
    public bool On { get; set; }
}
