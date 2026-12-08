using Management.Api.Plugins.Hosting;
using Management.Api.Plugins.Sources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Management.Api.Controllers;

// Webhook sources (docs/plugins.md, 3.3): /api/hooks/<plugin>/<source>/<output>. No dashboard login; the
// source's own token is checked instead. Answers 202 as soon as the request is queued. The parameters
// are bound from the route only, so MVC never reads form bodies itself (the plugin gets the body).
[ApiController]
[Route("api/hooks")]
[AllowAnonymous]
public class HooksController(PluginHost host, TimeProvider time) : ControllerBase
{
    [AcceptVerbs("GET", "POST", "PUT")]
    [Route("{plugin}/{source}/{output}")]
    [RequestSizeLimit(WebhookRequest.MaxBodyBytes)]
    public async Task<IActionResult> Receive([FromRoute] string plugin, [FromRoute] string source, [FromRoute] string output,
        CancellationToken cancellationToken)
    {
        if (host.Definition(plugin)?.Sources.GetValueOrDefault(source) is not { Type: "webhook" } definition
            || !definition.Outputs.ContainsKey(output))
            return NotFound(new { message = $"There is no webhook {plugin}/{source}/{output}" });

        if (!WebhookRequest.Authorized(Request, definition.Settings.GetValueOrDefault("token")?.Text))
            return Unauthorized(new { message = "Missing or wrong token" });

        var raw = await WebhookRequest.ReadAsync(Request, cancellationToken);
        return host.Deliver(plugin, source, output, raw, time.GetUtcNow())
            ? Accepted(new { accepted = true })
            : NotFound(new { message = $"There is no webhook {plugin}/{source}/{output}" });
    }
}
