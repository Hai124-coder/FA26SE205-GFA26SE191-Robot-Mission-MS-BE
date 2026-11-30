using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Seeder;

/// <summary>Sample accounts of the mock. Existing accounts keep their password, role and status.</summary>
internal static class AccountSeeder
{
    internal static async Task RunAsync(RobotMissionDbContext db, string? password, Action<string, bool> count, Action<string> warn)
    {
        var hasher = new PasswordHasher<User>();
        foreach (var spec in ReferenceCatalog.Accounts)
        {
            var lower = spec.Username.ToLowerInvariant();
            var existing = await db.Users.Include(x => x.Role).OrderBy(x => x.DeletedAt != null).FirstOrDefaultAsync(x => x.Username.ToLower() == lower);
            count(nameof(User), existing is null);
            if (existing is not null)
            {
                if (existing.Role.Name != spec.Role) warn($"Account {spec.Username} already exists with another role; left unchanged.");
                else if (spec.Fixed && !existing.IsFixed && !await db.Users.AnyAsync(x => x.IsFixed)) existing.IsFixed = true;
                warn($"Account {spec.Username} already exists; its password was not changed.");
                continue;
            }
            if (password is null || password.Length is < 8 or > 1024 || !password.Any(char.IsLetter) || !password.Any(char.IsDigit)
                || string.Equals(password, spec.Username, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Seeder:DefaultPassword is missing or too weak (8+ characters, letters and digits, not a username).");
            var role = await db.Roles.SingleAsync(x => x.Name == spec.Role);
            var zone = spec.Floor is null ? null : await db.Zones.SingleAsync(x => x.Code == spec.Floor);
            var user = new User
            {
                Id = Guid.NewGuid(), Username = spec.Username, FullName = spec.FullName, RoleId = role.Id, ZoneId = zone?.Id,
                IsActive = spec.Active, IsFixed = spec.Fixed && !await db.Users.AnyAsync(x => x.IsFixed), CreatedAt = DateTime.UtcNow
            };
            user.PasswordHash = hasher.HashPassword(user, password);
            db.Users.Add(user);
            await db.SaveChangesAsync();
            if (user.IsActive != spec.Active)
                throw new InvalidOperationException($"Account {spec.Username}: IsActive was not stored as requested.");
        }
        await db.SaveChangesAsync();
    }
}
