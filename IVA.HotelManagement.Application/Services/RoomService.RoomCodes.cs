using System.Globalization;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

public partial class RoomService
{
    // Create, rename, alias removal and iCal settings use the same tenant-scoped gate.
    // The room transaction also coordinates with a feed that was fetched before a rename.
    public async Task<RoomCodeRenameResult> RenameRoomCodeAsync(int roomId, string? newCode, string? expectedCode = null)
    {
        var code = newCode?.Trim();
        var error = RoomCodeRules.Validate(code);
        if (error != null) return new(false, error);
        await using var gate = await _roomRepository.AcquireChannexMutationLockAsync();
        try
        {
            return await RoomAllocationLock.RunAsync(_context, new[] { roomId }, async () =>
            {
                var room = await _context.Rooms.SingleOrDefaultAsync(r => r.Id == roomId);
                if (room == null) return new RoomCodeRenameResult(false, "Oda bulunamadı.");
                // A scoped service may already have loaded this room before waiting for the gate.
                // Reload after acquiring the lock so aliases always refer to the committed old code.
                await _context.Entry(room).ReloadAsync();
                if (expectedCode != null && expectedCode != room.RoomCode)
                    return new(false, "Oda kodu değişmiş. Sayfayı yenileyip tekrar deneyin.");
                if (string.Equals(room.RoomCode, code, StringComparison.OrdinalIgnoreCase))
                    return new(false, "Yeni oda kodu mevcut koddan farklı olmalıdır; yalnız büyük/küçük harf değiştirilemez.");
                var conflict = await CodeConflictAsync(code!, roomId);
                if (conflict != null) return new(false, conflict);

                var oldCode = room.RoomCode;
                var oldKeys = RoomCodeRules.IcalKeys(oldCode).ToArray();
                var newKeys = RoomCodeRules.IcalKeys(code!).ToArray();
                var oldAlias = RoomCodeRules.AliasKey(oldCode);
                var newAlias = RoomCodeRules.AliasKey(code!);
                var keys = oldKeys.Concat(newKeys).Append(oldAlias).Append(newAlias).ToArray();
                var settings = await _context.SiteSettings.Where(s => keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key);
                var moved = 0;
                for (var i = 0; i < oldKeys.Length; i++)
                {
                    settings.TryGetValue(oldKeys[i], out var old);
                    settings.TryGetValue(newKeys[i], out var target);
                    if (old == null)
                    {
                        if (target != null) _context.SiteSettings.Remove(target);
                        continue;
                    }
                    if (target == null)
                    {
                        target = new SiteSetting { Key = newKeys[i] };
                        _context.SiteSettings.Add(target);
                    }
                    target.Value = old.Value;
                    target.Description = old.Description;
                    target.UpdatedAt = DateTime.UtcNow;
                    _context.SiteSettings.Remove(old);
                    moved++;
                }
                if (!settings.TryGetValue(oldAlias, out var alias))
                {
                    alias = new SiteSetting { Key = oldAlias };
                    _context.SiteSettings.Add(alias);
                }
                alias.Value = roomId.ToString(CultureInfo.InvariantCulture);
                alias.UpdatedAt = DateTime.UtcNow;
                if (settings.TryGetValue(newAlias, out var restored)) _context.SiteSettings.Remove(restored);
                // Provider UIDs, bindings, room IDs, reservations and prices stay attached to the same room.
                room.RoomCode = code!;
                await _context.SaveChangesAsync();
                return new(true, OldCode: oldCode, NewCode: code, MovedSettings: moved);
            });
        }
        catch { _context.ChangeTracker.Clear(); throw; }
    }

    private async Task<string?> CodeConflictAsync(string code, int? ownRoomId)
    {
        // New codes cannot introduce case-only collisions, including historical iCal addresses.
        var codes = await _context.Rooms.Where(r => ownRoomId == null || r.Id != ownRoomId)
            .Select(r => r.RoomCode).ToListAsync();
        if (codes.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
            return $"'{code}' oda kodu zaten kullanılıyor.";
        var aliases = await _context.SiteSettings.Where(s => s.Key.StartsWith(RoomCodeRules.AliasPrefix))
            .Select(s => new { s.Key, s.Value }).ToListAsync();
        var owner = ownRoomId?.ToString(CultureInfo.InvariantCulture);
        if (aliases.Any(s => string.Equals(s.Key[RoomCodeRules.AliasPrefix.Length..], code, StringComparison.OrdinalIgnoreCase)
            && (owner == null || s.Value != owner)))
            return $"'{code}' eski bir iCal adresi için ayrılmış. Önce ilgili odanın eski adresini kaldırın.";
        return null;
    }

    public async Task<IReadOnlyList<string>> GetRoomCodeAliasesAsync(int roomId)
    {
        if (!await _context.Rooms.AnyAsync(r => r.Id == roomId)) return Array.Empty<string>();
        var owner = roomId.ToString(CultureInfo.InvariantCulture);
        var keys = await _context.SiteSettings.Where(s => s.Key.StartsWith(RoomCodeRules.AliasPrefix) && s.Value == owner)
            .Select(s => s.Key).ToListAsync();
        return keys.Select(k => k[RoomCodeRules.AliasPrefix.Length..]).Order(StringComparer.Ordinal).ToArray();
    }

    public async Task<(bool Success, string? Error)> RemoveRoomCodeAliasAsync(int roomId, string? alias)
    {
        await using var gate = await _roomRepository.AcquireChannexMutationLockAsync();
        return await RoomAllocationLock.RunAsync(_context, new[] { roomId }, async () =>
        {
            if (!await _context.Rooms.AnyAsync(r => r.Id == roomId)) return (false, "Oda bulunamadı.");
            var key = RoomCodeRules.AliasKey(alias ?? "");
            var owner = roomId.ToString(CultureInfo.InvariantCulture);
            var row = await _context.SiteSettings.SingleOrDefaultAsync(s => s.Key == key && s.Value == owner);
            if (row == null) return (false, "Eski iCal adresi bulunamadı.");
            _context.SiteSettings.Remove(row);
            await _context.SaveChangesAsync();
            return (true, (string?)null);
        });
    }

    public async Task<(bool Success, string? Error)> UpdateIcalSettingsAsync(IReadOnlyDictionary<string, string> values)
    {
        await using var gate = await _roomRepository.AcquireChannexMutationLockAsync();
        var rooms = await _context.Rooms.AsNoTracking().Where(r => r.IsActive).Select(r => new { r.Id, r.RoomCode }).ToListAsync();
        return await RoomAllocationLock.RunAsync(_context, rooms.Select(r => r.Id), async () =>
        {
            var expected = rooms.SelectMany(r => RoomCodeRules.IcalKeys(r.RoomCode)).ToHashSet(StringComparer.Ordinal);
            var urls = rooms.SelectMany(r => RoomCodeRules.Platforms.Select(p => $"ical_{p}_{r.RoomCode}")).ToArray();
            if (values.Keys.Any(k => !expected.Contains(k)) || urls.Any(k => !values.ContainsKey(k)))
                return (false, "Oda listesi veya kodları değişmiş. Sayfayı yenileyip iCal ayarlarını tekrar kaydedin.");
            if (values.Values.Any(v => v.Trim().Length > 1000))
                return (false, "iCal adresi en fazla 1000 karakter olabilir.");
            var rows = await _context.SiteSettings.Where(s => expected.Contains(s.Key)).ToDictionaryAsync(s => s.Key);
            foreach (var key in expected)
            {
                if (!rows.TryGetValue(key, out var row))
                {
                    row = new SiteSetting { Key = key };
                    _context.SiteSettings.Add(row);
                }
                var value = values.GetValueOrDefault(key, "").Trim();
                row.Value = !urls.Contains(key, StringComparer.Ordinal)
                    ? (value.Split(',').Any(v => v == "true") ? "true" : "false") : value;
                row.UpdatedAt = DateTime.UtcNow;
            }
            await _context.SaveChangesAsync();
            return (true, (string?)null);
        });
    }
}
