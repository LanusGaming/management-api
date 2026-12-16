using Management.Api.Plugins.Language;
using Management.Api.Plugins.Loading;

namespace Management.Api.Tests.Runtime;

// The shipped docker.yaml against the event sequences Docker really sends
public class DockerScenarioTests
{
    [Fact]
    public async Task A_stop_or_an_update_is_not_a_crash()
    {
        var h = EngineHarness.Docker();

        // docker stop / compose recreate: kill (15), kill (9), stop, die, destroy, create, start
        await h.Docker("kill", "jellyfin");
        await h.Docker("kill", "jellyfin");
        await h.Docker("stop", "jellyfin");
        await h.Advance(1);
        await h.Docker("die", "jellyfin", exitCode: 137);
        await h.Docker("destroy", "jellyfin", imageId: "sha:old");
        await h.Docker("create", "jellyfin", imageId: "sha:new");
        await h.Docker("start", "jellyfin", imageId: "sha:new");
        await h.Advance(TimeSpan.FromMinutes(15));

        Assert.Empty(h.OpenStates);
        Assert.Empty(h.Stored("unexpected_die"));
        Assert.Empty(h.Sink.Errors);
    }

    [Fact]
    public async Task One_off_containers_that_are_removed_right_away_are_not_crashes()
    {
        var h = EngineHarness.Docker();

        // docker run --rm / compose run --rm: the container exits and Docker removes it at once
        await h.Docker("die", "adoring_sammet", exitCode: 1);
        h.Time.Now += TimeSpan.FromMilliseconds(20); // Docker removes it a few ms later
        await h.Docker("destroy", "adoring_sammet");
        await h.Docker("die", "games-steam-prefill-run-78c4e8a92df1", exitCode: 0);
        await h.Advance(1);
        await h.Docker("destroy", "games-steam-prefill-run-78c4e8a92df1");
        await h.Advance(TimeSpan.FromMinutes(15));

        Assert.Empty(h.OpenStates);
        Assert.Empty(h.Stored("unexpected_die"));
        Assert.Empty(h.Sink.Occurred.Where(o => o.Occurrence.Severity is not null));
        Assert.Empty(h.Sink.Errors);
    }

    [Fact]
    public async Task A_crash_opens_crashed_and_a_stable_restart_ends_it()
    {
        var h = EngineHarness.Docker();

        await h.Docker("die", "jellyfin", exitCode: 1);
        await h.Advance(10); // decided 10 s after the die (was the container removed?)
        var crashed = h.Open("crashed", "jellyfin");
        Assert.NotNull(crashed);
        Assert.Equal("jellyfin crashed (exit code 1)", crashed.Message);
        Assert.Equal(Severity.Warning, crashed.Severity);

        await h.Advance(5);
        await h.Docker("start", "jellyfin");
        await h.Advance(60);
        Assert.Null(h.Open("down", "jellyfin")); // it came back within 60 s

        await h.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(h.Open("crashed", "jellyfin"));
        Assert.Equal("jellyfin has been running again for 2 min", crashed.EndMessage);
        Assert.Equal(TimeSpan.FromSeconds(15), crashed.Duration);
        Assert.Contains(h.Sink.Ended, e => e.State == crashed && e.Notify);
    }

    [Fact]
    public async Task A_container_that_doesnt_come_back_is_down()
    {
        var h = EngineHarness.Docker();

        await h.Docker("die", "jellyfin", exitCode: 1);
        await h.Advance(59);
        Assert.Null(h.Open("down", "jellyfin"));

        await h.Advance(2);
        var down = h.Open("down", "jellyfin");
        Assert.NotNull(down);
        Assert.Equal("jellyfin stopped unexpectedly (exit code 1) and didn't come back", down.Message);
        Assert.Equal(EngineHarness.Start, down.OpenedAt); // the time of the die, not of the decision

        await h.Advance(TimeSpan.FromMinutes(5));
        await h.Docker("start", "jellyfin");
        Assert.Null(h.Open("down", "jellyfin"));
        Assert.Equal("jellyfin is running again after 6 min 1 s", down.EndMessage);
    }

    [Fact]
    public async Task Repeated_crashes_are_a_crash_loop()
    {
        var h = EngineHarness.Docker();

        for (var i = 0; i < 3; i++)
        {
            await h.Docker("die", "jellyfin", exitCode: 1);
            await h.Advance(5);
            await h.Docker("start", "jellyfin");
            await h.Advance(55);
        }

        var loop = h.Open("crash_loop", "jellyfin");
        Assert.NotNull(loop);
        Assert.Equal("jellyfin crashed 3 times in 10 min", loop.Message);

        // crashed never got 2 stable minutes, so the later crashes were repeats of the same state
        var crashed = h.Open("crashed", "jellyfin");
        Assert.Equal(2, crashed!.Repeats);
        Assert.Single(h.Sink.Occurred, o => o.Occurrence.Event == "crashed" && o.Opened);
        Assert.Null(h.Open("down", "jellyfin"));
    }

    [Fact]
    public async Task Out_of_memory_is_its_own_critical_state()
    {
        var h = EngineHarness.Docker();

        await h.Docker("oom", "immich");
        await h.Docker("die", "immich", exitCode: 137);
        await h.Advance(10);

        Assert.Equal("immich was killed for running out of memory", h.Open("out_of_memory", "immich")!.Message);
        Assert.NotNull(h.Open("crashed", "immich"));
    }

    [Fact]
    public async Task Healthchecks_open_and_end_unhealthy()
    {
        var h = EngineHarness.Docker();

        await h.Docker("health_status: unhealthy", "anki-desktop");
        var state = h.Open("unhealthy_container", "anki-desktop");
        Assert.Equal("anki-desktop is unhealthy", state!.Message);

        await h.Advance(TimeSpan.FromMinutes(3));
        await h.Docker("health_status: healthy", "anki-desktop");
        Assert.Equal("anki-desktop is healthy again after 3 min", state.EndMessage);
    }

    [Fact]
    public async Task The_state_after_a_reconnect_ends_and_opens_states()
    {
        var h = EngineHarness.Docker();
        await h.Docker("die", "jellyfin", exitCode: 1);
        await h.Advance(61);
        Assert.NotNull(h.Open("down", "jellyfin"));

        // What the docker source sends for every container after (re)connecting
        await h.Docker("state", "jellyfin", status: "running", health: "unhealthy");

        Assert.Null(h.Open("down", "jellyfin"));
        Assert.NotNull(h.Open("unhealthy_container", "jellyfin"));
        Assert.Empty(h.Stored("start"));
    }

    [Fact]
    public async Task Updates_with_a_new_image_are_recorded()
    {
        var h = EngineHarness.Docker();

        await h.Docker("destroy", "gitea", imageId: "sha:old");
        await h.Advance(2);
        await h.Docker("create", "gitea", imageId: "sha:new");
        await h.Docker("destroy", "vault", imageId: "sha:same");
        await h.Docker("create", "vault", imageId: "sha:same");

        var updated = Assert.Single(h.Stored("updated"));
        Assert.Equal("gitea", updated.Key);
        Assert.Equal(Severity.Debug, updated.Severity);
        Assert.Equal("gitea was updated to a new image", updated.Message);
        Assert.Equal(Value.String("sha:old"), updated.Data["old_image_id"]);
        Assert.Equal(Value.String("sha:new"), updated.Data["image_id"]);
    }

    [Fact]
    public async Task Containers_are_kept_apart_by_key()
    {
        var h = EngineHarness.Docker();

        await h.Docker("kill", "vault");
        await h.Docker("die", "jellyfin", exitCode: 1);  // vault's kill doesn't make this intentional
        await h.Docker("start", "immich");
        await h.Advance(TimeSpan.FromMinutes(5));

        Assert.NotNull(h.Open("crashed", "jellyfin"));
        Assert.NotNull(h.Open("down", "jellyfin"));
    }

    [Fact]
    public async Task Building_blocks_are_stored_only_when_a_window_needs_them()
    {
        var h = EngineHarness.Docker();

        await h.Docker("kill", "jellyfin");
        await h.Docker("create", "jellyfin", imageId: "sha:a");
        await h.Docker("die", "vault", exitCode: 1);
        await h.Advance(10);

        Assert.Single(h.Stored("kill"));                       // within(-30s, kill)
        Assert.Empty(h.Stored("create"));                      // no window names it
        var unexpected = Assert.Single(h.Stored("unexpected_die"));
        Assert.Equal("unexpected_die: vault", unexpected.Message); // default message
    }
}
