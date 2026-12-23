using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Tests;

// Historical-migration tests stop at an older schema. Writing a Tenant through the current EF model would also
// write columns that a later migration adds (e.g. Tenants.Kind, migration 47), so these tests insert the row
// with only the columns that exist at that point: required columns without a default get a neutral value.
internal static class LegacyTenantRows
{
    public static async Task InsertAsync(ApplicationDbContext db, Guid id, string slug, string name, bool isActive = false)
    {
        if (!db.Database.IsRelational())
        {
            // In-memory model tests have no historical schema: the current model is the schema.
            db.Tenants.Add(new IVA.HotelManagement.Core.Entities.Tenant { Id = id, Slug = slug, Name = name, IsActive = isActive });
            await db.SaveChangesAsync();
            return;
        }
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || '|' || data_type || '|' || is_nullable || '|' || (column_default IS NOT NULL)::text AS "Value"
            FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'Tenants'
            """).ToListAsync();
        var known = new Dictionary<string, object> { ["Id"] = id, ["Slug"] = slug, ["Name"] = name, ["IsActive"] = isActive };
        var names = new List<string>();
        var values = new List<object>();
        foreach (var column in columns.Select(c => c.Split('|')))
        {
            var (columnName, type, nullable, hasDefault) = (column[0], column[1], column[2] == "YES", column[3] == "true");
            if (known.TryGetValue(columnName, out var value)) { names.Add(columnName); values.Add(value); continue; }
            if (nullable || hasDefault) continue;
            names.Add(columnName);
            values.Add(type switch
            {
                "boolean" => false,
                "uuid" => Guid.Empty,
                "integer" or "bigint" or "smallint" => 0,
                "timestamp without time zone" or "timestamp with time zone" => DateTime.UtcNow,
                _ => ""
            });
        }
        var sql = $"INSERT INTO public.\"Tenants\" ({string.Join(", ", names.Select(n => "\"" + n + "\""))}) " +
                  $"VALUES ({string.Join(", ", names.Select((_, i) => "{" + i + "}"))})";
        await db.Database.ExecuteSqlRawAsync(sql, values);
    }
}
