using GSDDashboard.API.Data;
using GSDDashboard.API.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace GSDDashboard.API.Services;

/// <summary>
/// Shared audit for sick leaves and vacations (2026-11-30). SickLeaveService and
/// VacationService append a row here on every create/update/delete; the "Change log" tab
/// reads it back. The actor is the session KID (or "UI-MANUAL" / a system marker for
/// automatic writers), resolved to a display name against AppUserRoles when shown.
/// </summary>
public record LeaveChangeLogDto(
    int Id,
    string LeaveType,
    int LeaveId,
    string? EmployeeId,
    string? EmployeeName,
    string FirstDay,
    string LastDay,
    string ChangeType,
    string? ChangedBy,
    string? ChangedByName,
    string ChangedAt
);

public record LeaveChangeLogUserDto(string Kid, string? Name);

public sealed class LeaveChangeLogService
{
    private readonly GSDContext _db;
    public LeaveChangeLogService(GSDContext db) => _db = db;

    /// <summary>Appends one change event. Call within the caller's unit of work.</summary>
    public void Append(
        string leaveType,
        int leaveId,
        string? employeeId,
        string? employeeName,
        DateOnly firstDay,
        DateOnly lastDay,
        string changeType,
        string? changedBy)
    {
        _db.LeaveChangeLogs.Add(new LeaveChangeLog
        {
            LeaveType    = leaveType,
            LeaveId      = leaveId,
            EmployeeId   = employeeId,
            EmployeeName = string.IsNullOrWhiteSpace(employeeName) ? null : employeeName.Trim(),
            FirstDay     = firstDay,
            LastDay      = lastDay,
            ChangeType   = changeType,
            ChangedBy    = string.IsNullOrWhiteSpace(changedBy) ? null : changedBy,
            ChangedAt    = DateTime.UtcNow,
        });
    }

    /// <summary>
    /// Change events for one leave type, newest first. <paramref name="from"/>/<paramref name="to"/>
    /// are Berlin calendar days (inclusive); both default to today. <paramref name="user"/>
    /// filters by the actor's KID.
    /// </summary>
    public async Task<List<LeaveChangeLogDto>> GetAsync(
        string leaveType, DateOnly? from, DateOnly? to, string? user)
    {
        var effFrom = from ?? BerlinTime.Today;
        var effTo   = to   ?? BerlinTime.Today;

        // Convert the Berlin calendar-day window to UTC instants so ChangedAt (stored UTC)
        // can be compared against it — the same Europe/Berlin rule every UI time uses.
        var fromUtc = TimeZoneInfo.ConvertTimeToUtc(effFrom.ToDateTime(TimeOnly.MinValue), BerlinTime.Zone);
        var toUtc   = TimeZoneInfo.ConvertTimeToUtc(effTo.ToDateTime(TimeOnly.MaxValue),  BerlinTime.Zone);

        var query = _db.LeaveChangeLogs
            .Where(x => x.LeaveType == leaveType)
            .Where(x => x.ChangedAt >= fromUtc && x.ChangedAt <= toUtc);
        if (!string.IsNullOrWhiteSpace(user))
            query = query.Where(x => x.ChangedBy == user);

        var rows = await query.OrderByDescending(x => x.ChangedAt).ToListAsync();

        var kids = rows.Select(r => r.ChangedBy).Where(k => !string.IsNullOrWhiteSpace(k)).Distinct().ToList();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (kids.Count > 0)
        {
            names = await _db.AppUserRoles
                .Where(r => kids.Contains(r.Kid) && r.Kid != "")
                .ToDictionaryAsync(r => r.Kid, r => r.DisplayName, StringComparer.OrdinalIgnoreCase);
        }

        return rows.Select(r => new LeaveChangeLogDto(
            r.Id,
            r.LeaveType,
            r.LeaveId,
            r.EmployeeId,
            r.EmployeeName,
            r.FirstDay.ToString("yyyy-MM-dd"),
            r.LastDay.ToString("yyyy-MM-dd"),
            r.ChangeType,
            r.ChangedBy,
            r.ChangedBy != null && names.TryGetValue(r.ChangedBy, out var n) ? n : r.ChangedBy,
            BerlinTime.Stamp(r.ChangedAt, "yyyy-MM-dd HH:mm") ?? ""
        )).ToList();
    }

    /// <summary>Distinct actors (KID + display name) that have ever changed this leave type.</summary>
    public async Task<List<LeaveChangeLogUserDto>> GetUsersAsync(string leaveType)
    {
        var kids = await _db.LeaveChangeLogs
            .Where(x => x.LeaveType == leaveType && x.ChangedBy != null)
            .Select(x => x.ChangedBy!)
            .Distinct()
            .ToListAsync();

        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (kids.Count > 0)
        {
            names = await _db.AppUserRoles
                .Where(r => kids.Contains(r.Kid) && r.Kid != "")
                .ToDictionaryAsync(r => r.Kid, r => r.DisplayName, StringComparer.OrdinalIgnoreCase);
        }

        return kids
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .Select(k => new LeaveChangeLogUserDto(k, names.TryGetValue(k, out var n) ? n : k))
            .ToList();
    }
}
