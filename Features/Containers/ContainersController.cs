using System.Text.Json;
using System.Text.Json.Serialization;
using Management.Api.Features.Shared;
using Management.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Management.Api.Features.Containers;

// What containers exist and what state they're in (docs/api.md, section 4). Asked from Docker at the
// moment of the request, so it's always current. No metric values: those are /api/metrics.
[ApiController]
[Route("api/containers")]
[Authorize]
public class ContainersController(DockerClient docker) : ControllerBase
{
    public const string StackLabel = "com.docker.compose.project";

    public record Container(string Name, string? Stack, string Image, string State, string? Health, DateTimeOffset? StartedAt);

    public sealed record Port(string Container, string? HostIp, string? HostPort);
    public sealed record Mount(string Type, string? Source, string Destination, bool ReadOnly);
    public sealed record RestartPolicy(string Name, int MaximumRetryCount);

    public sealed record ContainerDetail(
        string Name, string? Stack, string Image, string State, string? Health, DateTimeOffset? StartedAt,
        string Id, DateTimeOffset CreatedAt, string ImageId, RestartPolicy RestartPolicy, List<Port> Ports,
        List<string> Networks, List<Mount> Mounts, Dictionary<string, string> Labels)
        : Container(Name, Stack, Image, State, Health, StartedAt);

    [HttpGet]
    public async Task<ListResponse<Container>> List(CancellationToken cancellationToken)
    {
        var summaries = await GetAsync<List<DockerListItem>>("/containers/json?all=true", cancellationToken) ?? [];
        // The list has no start time and only a health hint in its status text, so each one is inspected
        var inspected = await Task.WhenAll(summaries.Select(s => InspectAsync(s.Id, cancellationToken)));
        var items = inspected.OfType<DockerInspect>().Select(i => (Container)ToDetail(i))
            .OrderBy(c => c.Stack ?? "￿").ThenBy(c => c.Name).ToList();
        return new ListResponse<Container>(items, null);
    }

    [HttpGet("{name}")]
    public async Task<IActionResult> Get(string name, CancellationToken cancellationToken)
    {
        if (await InspectAsync(name, cancellationToken) is not { } inspect)
            return Problems.Create(404, $"There is no container named {name}",
                new Dictionary<string, object?> { ["container"] = name }).ToResult();
        return Ok(ToDetail(inspect));
    }

    private static ContainerDetail ToDetail(DockerInspect i) => new(
        Name: i.Name.TrimStart('/'),
        Stack: i.Config.Labels?.GetValueOrDefault(StackLabel),
        Image: i.Config.Image,
        State: i.State.Status,
        Health: i.State.Health?.Status is { Length: > 0 } health ? health : null,
        StartedAt: i.State.Status is "running" or "paused" or "restarting" ? ParseTime(i.State.StartedAt) : null,
        Id: i.Id,
        CreatedAt: ParseTime(i.Created) ?? DateTimeOffset.MinValue,
        ImageId: i.Image,
        RestartPolicy: new RestartPolicy(i.HostConfig.RestartPolicy?.Name is { Length: > 0 } policy ? policy : "no",
            i.HostConfig.RestartPolicy?.MaximumRetryCount ?? 0),
        Ports: [.. (i.NetworkSettings.Ports ?? []).SelectMany(p => p.Value is { Count: > 0 } bindings
            ? bindings.Select(b => new Port(p.Key, b.HostIp, b.HostPort))
            : [new Port(p.Key, null, null)]).OrderBy(p => p.Container)],
        Networks: [.. (i.NetworkSettings.Networks ?? []).Keys.Order()],
        Mounts: [.. (i.Mounts ?? []).Select(m => new Mount(m.Type, m.Source, m.Destination, !m.RW))],
        Labels: i.Config.Labels ?? []);

    // Docker writes "0001-01-01T00:00:00Z" for "never"
    private static DateTimeOffset? ParseTime(string? text) =>
        DateTimeOffset.TryParse(text, out var time) && time.Year > 1 ? time : null;

    private async Task<DockerInspect?> InspectAsync(string idOrName, CancellationToken cancellationToken) =>
        await GetAsync<DockerInspect>($"/containers/{Uri.EscapeDataString(idOrName)}/json", cancellationToken);

    // The names of all containers Docker knows, stopped ones too (also for /api/metrics/available)
    public static async Task<List<string>> NamesAsync(DockerClient docker, CancellationToken cancellationToken)
    {
        using var response = await docker.Http.GetAsync("/containers/json?all=true", cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        var items = await JsonSerializer.DeserializeAsync<List<DockerNames>>(body, cancellationToken: cancellationToken) ?? [];
        return items.Select(i => i.Names.FirstOrDefault()?.TrimStart('/')).OfType<string>().ToList();
    }

    private sealed record DockerNames([property: JsonPropertyName("Names")] List<string> Names);

    // null when Docker says 404 (the container doesn't exist, or was removed meanwhile)
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await docker.Http.GetAsync(path, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return default;
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(body, cancellationToken: cancellationToken);
    }

    // The parts of Docker's answers used here (Docker Engine API: GET /containers/json, GET /containers/{id}/json)
    private sealed record DockerListItem([property: JsonPropertyName("Id")] string Id);

    private sealed record DockerInspect(
        [property: JsonPropertyName("Id")] string Id,
        [property: JsonPropertyName("Name")] string Name,
        [property: JsonPropertyName("Created")] string Created,
        [property: JsonPropertyName("Image")] string Image,
        [property: JsonPropertyName("State")] DockerState State,
        [property: JsonPropertyName("Config")] DockerConfig Config,
        [property: JsonPropertyName("HostConfig")] DockerHostConfig HostConfig,
        [property: JsonPropertyName("NetworkSettings")] DockerNetworkSettings NetworkSettings,
        [property: JsonPropertyName("Mounts")] List<DockerMount>? Mounts);

    private sealed record DockerState(
        [property: JsonPropertyName("Status")] string Status,
        [property: JsonPropertyName("StartedAt")] string? StartedAt,
        [property: JsonPropertyName("Health")] DockerHealth? Health);

    private sealed record DockerHealth([property: JsonPropertyName("Status")] string? Status);

    private sealed record DockerConfig(
        [property: JsonPropertyName("Image")] string Image,
        [property: JsonPropertyName("Labels")] Dictionary<string, string>? Labels);

    private sealed record DockerHostConfig([property: JsonPropertyName("RestartPolicy")] DockerRestartPolicy? RestartPolicy);

    private sealed record DockerRestartPolicy(
        [property: JsonPropertyName("Name")] string? Name,
        [property: JsonPropertyName("MaximumRetryCount")] int MaximumRetryCount);

    private sealed record DockerNetworkSettings(
        [property: JsonPropertyName("Ports")] Dictionary<string, List<DockerPortBinding>?>? Ports,
        [property: JsonPropertyName("Networks")] Dictionary<string, JsonElement>? Networks);

    private sealed record DockerPortBinding(
        [property: JsonPropertyName("HostIp")] string? HostIp,
        [property: JsonPropertyName("HostPort")] string? HostPort);

    private sealed record DockerMount(
        [property: JsonPropertyName("Type")] string Type,
        [property: JsonPropertyName("Source")] string? Source,
        [property: JsonPropertyName("Destination")] string Destination,
        [property: JsonPropertyName("RW")] bool RW);
}
