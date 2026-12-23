using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

public class AppLogService : IAppLogService
{
    private readonly ApplicationDbContext _context;

    // Serilog'un standart seviyeleri - DB'de hiç kayıt yoksa dahi dropdown'da görünsünler
    private static readonly string[] StandardLevels =
    {
        "Verbose", "Debug", "Information", "Warning", "Error", "Fatal"
    };

    public AppLogService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<PagedResult<AppLogListDto>> GetFilteredAsync(AppLogFilterDto filter)
    {
        var query = BuildQuery(filter);

        var totalCount = await query.CountAsync();

        var page = filter.Page < 1 ? 1 : filter.Page;
        var pageSize = filter.PageSize is < 10 or > 500 ? 50 : filter.PageSize;

        var items = await query
            .OrderByDescending(l => l.TimeStamp)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(l => new AppLogListDto
            {
                Id = l.Id,
                TimeStamp = l.TimeStamp,
                Level = l.Level ?? "",
                Message = l.Message,
                MessageTemplate = l.MessageTemplate,
                Exception = l.Exception,
                Properties = l.Properties,
                ConversationId = l.ConversationId
            })
            .ToListAsync();

        return new PagedResult<AppLogListDto>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    public async Task<List<string>> GetDistinctLevelsAsync()
    {
        var dbLevels = (await _context.AppLogs
            .Select(l => l.Level)
            .Where(l => !string.IsNullOrEmpty(l))
            .Distinct()
            .ToListAsync())
            .Select(l => l!)
            .ToList();

        var merged = StandardLevels
            .Union(dbLevels!, StringComparer.OrdinalIgnoreCase)
            .Distinct()
            .ToList();

        // Sabit, mantıklı bir sıraya diz
        var order = new[] { "Verbose", "Debug", "Information", "Warning", "Error", "Fatal" };
        return merged
            .OrderBy(l => Array.IndexOf(order, l) is var idx && idx >= 0 ? idx : 99)
            .ThenBy(l => l)
            .ToList();
    }

    public async Task<(bool Success, string? Error)> DeleteAsync(int id)
    {
        var log = await _context.AppLogs.FindAsync(id);
        if (log == null)
            return (false, "Log kaydı bulunamadı.");

        _context.AppLogs.Remove(log);
        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<(bool Success, string? Error, int DeletedCount)> DeleteManyAsync(List<int> ids)
    {
        if (ids == null || ids.Count == 0)
            return (false, "Silinecek kayıt seçilmedi.", 0);

        var logs = await _context.AppLogs.Where(l => ids.Contains(l.Id)).ToListAsync();
        if (logs.Count == 0)
            return (false, "Seçilen log kayıtları bulunamadı.", 0);

        _context.AppLogs.RemoveRange(logs);
        await _context.SaveChangesAsync();
        return (true, null, logs.Count);
    }

    public async Task<(bool Success, string? Error, int DeletedCount)> DeleteAllFilteredAsync(AppLogFilterDto filter)
    {
        var query = BuildQuery(filter);

        // Büyük tablolarda tek seferde yüklemeyi önlemek için ExecuteDeleteAsync kullan
        var deletedCount = await query.ExecuteDeleteAsync();

        return (true, null, deletedCount);
    }

    private IQueryable<Core.Entities.AppLog> BuildQuery(AppLogFilterDto filter)
    {
        var query = _context.AppLogs.AsQueryable();

        if (!string.IsNullOrWhiteSpace(filter.Level))
            query = query.Where(l => l.Level == filter.Level);

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var term = filter.Search.Trim();
            query = query.Where(l =>
                (l.Message != null && l.Message.Contains(term)) ||
                (l.Exception != null && l.Exception.Contains(term)) ||
                (l.MessageTemplate != null && l.MessageTemplate.Contains(term)));
        }

        if (!string.IsNullOrWhiteSpace(filter.ConversationId))
        {
            var cid = filter.ConversationId.Trim();
            query = query.Where(l => l.ConversationId != null && l.ConversationId.Contains(cid));
        }

        if (filter.DateFrom.HasValue)
            query = query.Where(l => l.TimeStamp >= filter.DateFrom.Value.Date);

        if (filter.DateTo.HasValue)
            query = query.Where(l => l.TimeStamp < filter.DateTo.Value.Date.AddDays(1));

        return query;
    }
}