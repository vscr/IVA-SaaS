using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Platform;

/// <summary>Creates only a new, allowlisted platform login in an already migrated database.</summary>
public static class PlatformOwnerBootstrap
{
    public const string MarkerType = "iva:platform-owner-bootstrap";
    public const string MarkerValue = "v1";

    public static async Task<int> RunAsync(IServiceProvider services, IConfiguration configuration)
    {
        var email = Environment.GetEnvironmentVariable("IVA_BOOTSTRAP_OWNER_EMAIL")?.Trim();
        var fullName = Environment.GetEnvironmentVariable("IVA_BOOTSTRAP_OWNER_FULL_NAME")?.Trim();
        var password = Environment.GetEnvironmentVariable("IVA_BOOTSTRAP_OWNER_PASSWORD");
        var allowed = configuration.GetSection("Platform:Owners").Get<string[]>() ?? [];

        if (string.IsNullOrWhiteSpace(email) || !new EmailAddressAttribute().IsValid(email)
            || string.IsNullOrWhiteSpace(fullName) || fullName.Length > 100
            || string.IsNullOrEmpty(password)
            || !allowed.Any(owner => string.Equals(owner?.Trim(), email, StringComparison.OrdinalIgnoreCase)))
        {
            Console.Error.WriteLine("Platform owner bootstrap: email, full name, password and an exact email entry in Platform:Owners are required.");
            return 1;
        }

        try
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (!await db.Database.CanConnectAsync() || (await db.Database.GetPendingMigrationsAsync()).Any())
            {
                Console.Error.WriteLine("Platform owner bootstrap: database is unavailable or migrations are pending.");
                return 1;
            }

            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var existing = await users.FindByEmailAsync(email) ?? await users.FindByNameAsync(email);
            if (existing is not null)
            {
                var claims = await users.GetClaimsAsync(existing);
                if (claims.Any(claim => claim.Type == MarkerType && claim.Value == MarkerValue))
                {
                    Console.WriteLine("Platform owner bootstrap: account was already bootstrapped; no changes made.");
                    return 0;
                }

                Console.Error.WriteLine("Platform owner bootstrap: account already exists without bootstrap marker; no changes made.");
                return 1;
            }

            // Commit the user and its marker together so a failed claim write cannot leave an
            // unmarked account that the next invocation cannot safely recognize.
            await using var transaction = await db.Database.BeginTransactionAsync();
            var user = new ApplicationUser { UserName = email, Email = email, FullName = fullName };
            var created = await users.CreateAsync(user, password);
            if (!created.Succeeded)
            {
                Console.Error.WriteLine("Platform owner bootstrap: Identity rejected the account or password; no changes made.");
                return 1;
            }

            var marked = await users.AddClaimAsync(user, new Claim(MarkerType, MarkerValue));
            if (!marked.Succeeded)
            {
                Console.Error.WriteLine("Platform owner bootstrap: could not mark the account; no changes committed.");
                return 1;
            }

            await transaction.CommitAsync();
            Console.WriteLine("Platform owner bootstrap: account created.");
            return 0;
        }
        catch (Exception)
        {
            // Exception messages can contain connection strings or provider data. Never print them
            // from a command that handles a password.
            Console.Error.WriteLine("Platform owner bootstrap: database or Identity operation failed; no success confirmed.");
            return 1;
        }
    }
}
