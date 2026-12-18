using System.Security.Claims;
using Management.Api.Features.Users;
using Management.Api.Tests.Runtime;
using Management.Api.Tests.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Management.Api.Tests.Users;

[Collection(DatabaseCollection.Name)]
public class UserControllerTests(DatabaseFixture database)
{
    private async Task<object?> WhoIs(SessionService sessions, long? userId)
    {
        var identity = userId is { } id
            ? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString())], SessionAuthenticationHandler.SchemeName)
            : new ClaimsIdentity();
        var controller = new UserController(database.NewContext(), sessions)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } },
        };
        return await controller.Get() switch
        {
            JsonResult json => json.Value,
            OkObjectResult ok => ok.Value,
            var other => throw new InvalidOperationException($"Unexpected {other}"),
        };
    }

    [DatabaseFact]
    public async Task Who_is_logged_in_is_null_for_nobody_and_for_deleted_accounts()
    {
        var db = database.NewContext();
        await db.Database.ExecuteSqlRawAsync("""TRUNCATE "Users", "Sessions" RESTART IDENTITY CASCADE""");
        var user = new User { Name = "tester", PasswordHash = "unused", Role = Role.Viewer, CreatedAt = EngineHarness.Start };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var sessions = new SessionService(database.Scopes, new ManualTime(EngineHarness.Start));
        var token = await sessions.CreateAsync(user.Id, null);

        Assert.Null(await WhoIs(sessions, null));
        Assert.Equal(new UserController.UserResponse(user.Id, "tester", "viewer"), await WhoIs(sessions, user.Id));

        await database.NewContext().Users.ExecuteDeleteAsync();
        Assert.Null(await WhoIs(sessions, user.Id));
        Assert.Null(await sessions.ValidateAsync(token)); // and the session is over
    }
}
