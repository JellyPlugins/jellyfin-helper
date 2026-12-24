using System.Net.Mime;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>
///     Reports whether the official Jellyfin SIMKL plugin is installed and active, so the config page can offer
///     SIMKL discovery.
/// </summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("JellyfinHelper/Simkl")]
[Produces(MediaTypeNames.Application.Json)]
public class SimklOfficialPluginController : ControllerBase
{
    private readonly IOfficialSimklPluginReader _officialPlugin;

    /// <summary>
    ///     Initializes a new instance of the <see cref="SimklOfficialPluginController"/> class.
    /// </summary>
    /// <param name="officialPlugin">Reader used to report whether the official SIMKL plugin is present.</param>
    public SimklOfficialPluginController(IOfficialSimklPluginReader officialPlugin)
    {
        _officialPlugin = officialPlugin;
    }

    /// <summary>
    ///     Reports whether the official Jellyfin SIMKL plugin is installed and active. Admin-only, so plugin
    ///     inventory is never exposed to normal users.
    /// </summary>
    /// <returns>A payload with a single <c>present</c> flag.</returns>
    [HttpGet("OfficialPluginStatus")]
    [ProducesResponseType(typeof(OfficialSimklPluginStatusResponse), StatusCodes.Status200OK)]
    public ActionResult<OfficialSimklPluginStatusResponse> GetOfficialPluginStatus()
    {
        return Ok(new OfficialSimklPluginStatusResponse { Present = _officialPlugin.IsPresent() });
    }
}
