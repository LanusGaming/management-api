namespace Management.Api.Features.Users;

public enum Role
{
    Admin,
    Viewer,
}

// An account (docs/api.md, section 3)
public class User
{
    public long Id { get; set; }
    public required string Name { get; set; }
    public required string PasswordHash { get; set; } // bcrypt
    public required Role Role { get; set; } // required: the enum's default would be Admin
    public DateTimeOffset CreatedAt { get; set; }
}

// A login. Id is the SHA-256 of the cookie value, never the value itself, so a copy of the database
// can't be used to log in.
public class Session
{
    public required string Id { get; set; }
    public long UserId { get; set; }
    public User User { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastUsedAt { get; set; }
    public string? UserAgent { get; set; }
}
