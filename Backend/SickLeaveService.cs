using ClosedXML.Excel;
using GSDDashboard.API.Data;
using GSDDashboard.API.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using SickLeaveModel = GSDDashboard.API.Data.Models.SickLeave;
using GSDDashboard.API.Services;
using GSDDashboard.API.Modules.Auth;
namespace GSDDashboard.API.Modules.SickLeave;

public record SickLeaveDto(
    int Id,
    string? EmployeeId,
    string? FirstName,
    string? LastName,
    string? FullName,
    string? TeamLeadName,
    string FirstDay,
    string LastDay,
    int? DurationDays,
    string? LeaveType,
    string? ChildName,
    string? Comments,
    string? SourceSheet,
    // True when this row exists only as an SL ShiftEntries row (manual /shifts cell):
    // there is no Krankmeldung record behind it to edit, end or delete.
    bool FromShift = false,
    // ── Merged-spell display fields (2026-10-16) ─────────────────────────────
    // Display ONLY; never used for edits. The row's own FirstDay/LastDay stay the
    // Krankmeldung's dates so Edit/Delete keep working, while these describe the whole
    // continuous spell (Krankmeldung + manual SL shift cells, weekends/holidays/OFF
    // bridged). Filled by SickLeavePeriodService — the one shared period rule.
    string? PeriodStart = null,
    string? PeriodEnd = null,
    int? PeriodDays = null,
    int? DaysSoFar = null,
    string? ExpectedReturn = null,
    // Per-employee total of DISTINCT working days across their periods (overlaps once).
    int TotalWorkingDays = 0
);

public record SickLeaveStatsDto(
    int TotalActive,
    double AverageDuration,
    int SelfCount,
    int ChildCount,
    List<TLBreakdownDto> ByTeamLead
);

public record TLBreakdownDto(string TeamLead, int Count);

public record CreateSickLeaveRequest(
    string? EmployeeId,
    string? FirstName,
    string? LastName,
    string StartDate,
    string EndDate,
    string? Type,
    string? ChildName,
    string? Notes
);

public record PatchSickLeaveRequest(
    string? StartDate,
    string? EndDate,
    string? Type,
    string? Notes
);

public record CreateSickLeaveResult(SickLeaveDto? Dto, string? Error);

public record PatchSickLeaveResult(SickLeaveDto? Dto, string? Error, bool NotFound = false, bool BadRequest = false);

public class SickLeaveService
{
    private readonly GSDContext _db;
    private readonly ShiftSyncService _shiftSync;
    private readonly ILogger<SickLeaveService> _logger;
    private readonly SickLeavePeriodService _periods;
    private readonly LeaveChangeLogService _changeLog;
    public SickLeaveService(GSDContext db, ShiftSyncService shiftSync, ILogger<SickLeaveService> logger,
        SickLeavePeriodService? periods = null, LeaveChangeLogService? changeLog = null)
    {
        _db = db; _shiftSync = shiftSync; _logger = logger;
        _periods = periods ?? new SickLeavePeriodService(db);
        _changeLog = changeLog ?? new LeaveChangeLogService(db);
    }

    private static string? FullNameOf(SickLeaveModel s) =>
        string.IsNullOrWhiteSpace($"{s.FirstName} {s.LastName}".Trim())
            ? null
            : $"{s.FirstName} {s.LastName}".Trim();

    // "SL" is the legacy spelling of the same thing as "Self" (older synced rows carry it);
    // "Child" is a child's sickness. All three are sick leave. The active queries used to
    // keep only SL/Self, which is why the Child card could never show a number — and why a
    // child's sickness never reached "Currently Sick" at all.
    // List (not HashSet) so EF Core translates Contains into a SQL IN clause.
    private static readonly List<string> SickLeaveTypes = new() { "SL", "Self", "Child" };

    private static bool IsValidLeaveType(string type) =>
        SickLeaveTypes.Any(t => string.Equals(t, type, StringComparison.OrdinalIgnoreCase));

    // SourceSheet marker for a row that came from the manual /shifts SL cell, not a record.
    private const string ShiftSourcedSheet = "Shifts";

    public async Task<List<SickLeaveDto>> GetSickLeavesAsync(
        string? from, string? to, string? teamLead, string? type, bool? activeOnly)
    {
        var fromDate = from != null && DateOnly.TryParse(from, out var fd) ? fd : DateOnly.MinValue;
        var toDate   = to   != null && DateOnly.TryParse(to,   out var td) ? td : DateOnly.MaxValue;
        var today    = DateOnly.FromDateTime(DateTime.Today);

        if (activeOnly == true)
        {
            // "Active only" must agree with the summary cards and with every other surface.
            var activeRows = await GetActiveSickAsync(today);
            if (!string.IsNullOrWhiteSpace(teamLead))
                activeRows = activeRows.Where(r => r.TeamLeadName == teamLead).ToList();
            if (!string.IsNullOrWhiteSpace(type))
                activeRows = activeRows.Where(r => r.LeaveType == type).ToList();
            return activeRows
                .OrderBy(r => r.TeamLeadName)
                .ThenBy(r => r.FullName)
                .ToList();
        }

        IQueryable<SickLeaveModel> query = _db.SickLeaves;
        query = query.Where(s => s.FirstDay <= toDate && s.LastDay >= fromDate);

        if (!string.IsNullOrWhiteSpace(teamLead))
            query = query.Where(s => s.TeamLeadName == teamLead);
        if (!string.IsNullOrWhiteSpace(type)) query = query.Where(s => s.LeaveType == type);
        var rows = await query.OrderBy(s => s.TeamLeadName).ThenBy(s => s.LastName).ToListAsync();
        var empIds = rows.Select(r => r.EmployeeId).Where(x => x != null).Distinct().ToList();
        var empMap = await _db.Employees.Where(e => empIds.Contains(e.EmployeeId)).ToDictionaryAsync(e => e.EmployeeId, e => e);
        var list = rows
            .Where(s => s.EmployeeId != null && empMap.ContainsKey(s.EmployeeId))
            .Select(s => MapSl(s, empMap[s.EmployeeId!]))
            .ToList();
        // Same shared spell rule as the active list / modal / Briefing, so "Days so far" and the
        // duration in a list can never disagree with the modal again.
        var sets = await _periods.BuildAsync(
            list.Select(r => r.EmployeeId!).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), fromDate, toDate);
        var distinctDays = await ComputeDistinctWorkingDaysAsync(
            list.Select(r => r.EmployeeId!).Distinct().ToList(), fromDate, toDate);
        return list.Select(r => ApplyPeriod(
            r with { TotalWorkingDays = distinctDays.GetValueOrDefault(r.EmployeeId ?? "") }, sets, today)).ToList();
    }

    public async Task<List<SickLeaveDto>> GetActiveOnDateAsync(DateOnly date)
        => await GetActiveSickAsync(date);

    public async Task<SickLeaveStatsDto> GetStatsAsync(string? from, string? to)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var active = await GetActiveSickAsync(today);
        // Every active row covers today by construction; DurationDays is now WORKING days.
        var avgDuration = active.Any()
            ? active.Average(s => (double)(s.DurationDays ?? 0))
            : 0;

        var byTL = active
            .GroupBy(s => (s.TeamLeadName ?? "Unknown").Trim())
            .Select(g => new TLBreakdownDto(g.Key, g.Count()))
            .OrderByDescending(x => x.Count)
            .ToList();

        return new SickLeaveStatsDto(
            active.Count,
            Math.Round(avgDuration, 1),
            // "Self" and its legacy spelling "SL" are both the agent's own sickness, so
            // TotalActive stays Self + Child instead of silently dropping one of them.
            active.Count(s => string.Equals(s.LeaveType, "Self", StringComparison.OrdinalIgnoreCase)
                           || string.Equals(s.LeaveType, "SL",   StringComparison.OrdinalIgnoreCase)),
            active.Count(s => string.Equals(s.LeaveType, "Child", StringComparison.OrdinalIgnoreCase)),
            byTL
        );
    }

    /// <summary>
    /// Who is sick on <paramref name="date"/>: the union the rest of Pulse already uses
    /// (<see cref="AvailabilityResolver.GetAbsentIdsAsync"/> — a SickLeaves record covering
    /// the date OR an SL ShiftEntries row on it), one row per employee.
    ///
    /// This page may not read SickLeaves alone. RTMs record ongoing sickness with the manual
    /// /shifts cell, which writes the SL ShiftEntry and (by design) no Krankmeldung row. On
    /// 2026-10-13 that made this page report 0 currently sick while the Dashboard
    /// ("onSL": 13), the Overview absence feed (SL: 13) and /shifts (13 rows) all reported
    /// the same 13 agents.
    ///
    /// A row that exists only as an SL ShiftEntry gets Id 0 and FromShift=true: there is no
    /// Krankmeldung to edit, end or delete, and the manual-shift rule means only a /shifts
    /// cell edit may change it.
    /// </summary>
    private async Task<List<SickLeaveDto>> GetActiveSickAsync(DateOnly date)
    {
        var records = await _db.SickLeaves
            .Where(s => s.FirstDay <= date && s.LastDay >= date
                     && s.LeaveType != null && SickLeaveTypes.Contains(s.LeaveType))
            .OrderBy(s => s.TeamLeadName).ThenBy(s => s.LastName)
            .ToListAsync();
        var empIds = records.Select(r => r.EmployeeId).Where(x => x != null).Distinct().ToList();
        var empMap = await _db.Employees.Where(e => empIds.Contains(e.EmployeeId))
            .ToDictionaryAsync(e => e.EmployeeId, e => e);
        var rows = records
            .Where(s => s.EmployeeId != null && empMap.ContainsKey(s.EmployeeId))
            .Select(s => MapSl(s, empMap[s.EmployeeId!]))
            .ToList();
        var covered = rows.Select(r => r.EmployeeId!).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var shiftSickIds = (await _db.ShiftEntries
                .Where(s => s.ShiftDate == date && s.ShiftType == "SL" && s.EmployeeId != null)
                .Select(s => s.EmployeeId!)
                .Distinct()
                .ToListAsync())
            .Where(id => !TestAccounts.IsExcluded(id))
            .ToList();
        var shiftEmpMap = await _db.Employees
            .Where(e => e.IsActive && shiftSickIds.Contains(e.EmployeeId))
            .ToDictionaryAsync(e => e.EmployeeId, e => e);

        foreach (var id in shiftSickIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (!shiftEmpMap.TryGetValue(id, out var emp)) continue; // unknown or inactive: nobody to report
            if (!covered.Add(id)) continue;                          // a Krankmeldung already describes them
            rows.Add(new SickLeaveDto(
                0, id, emp.FirstName, emp.LastName,
                !string.IsNullOrWhiteSpace(emp.FullName) ? emp.FullName
                    : $"{emp.FirstName} {emp.LastName}".Trim(),
                emp.TeamLeadName,
                date.ToString("yyyy-MM-dd"), date.ToString("yyyy-MM-dd"), 1,
                "Self", null, null, ShiftSourcedSheet, FromShift: true));
        }

        // 2026-10-16: the row above is only ONE day of the spell. RTMs record an ongoing
        // sickness as a chain of SL shift cells (plus the Krankmeldung it may have started
        // from), so before this the modal said "sick since today, expected return tomorrow,
        // 1d" for agents who had been sick for weeks. The merged spell is computed once here
        // by the shared rule and handed to every surface.
        var sets = await _periods.BuildAsync(
            rows.Select(r => r.EmployeeId!).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            date, date.AddDays(120));
        return rows.Select(r => ApplyPeriod(r, sets, date)).ToList();
    }

    /// <summary>
    /// Overlay the merged-spell display fields onto a row, leaving its own record dates
    /// (used by Edit/Delete) untouched.
    /// </summary>
    private static SickLeaveDto ApplyPeriod(
        SickLeaveDto dto, Dictionary<string, SickLeavePeriodService.PeriodSet> sets, DateOnly referenceDate)
    {
        if (dto.EmployeeId == null || !sets.TryGetValue(dto.EmployeeId, out var set)) return dto;
        var period = set.ActiveOn(referenceDate);
        if (period == null) return dto;
        return dto with
        {
            PeriodStart = period.FirstDay.ToString("yyyy-MM-dd"),
            PeriodEnd = period.LastDay.ToString("yyyy-MM-dd"),
            PeriodDays = period.CalendarDays,
            DaysSoFar = referenceDate.DayNumber - period.FirstDay.DayNumber + 1,
            ExpectedReturn = set.ExpectedReturn(period),
        };
    }

    private static SickLeaveDto MapSl(SickLeaveModel s, Employee? emp = null)
    {
        var fullName = !string.IsNullOrWhiteSpace(emp?.FullName)  ? emp!.FullName
                     : !string.IsNullOrWhiteSpace(emp?.FirstName) ? $"{emp.FirstName} {emp.LastName}".Trim()
                     : !string.IsNullOrWhiteSpace(s.FirstName)    ? $"{s.FirstName} {s.LastName}".Trim()
                     : null;
        var teamLead = emp?.TeamLeadName ?? s.TeamLeadName;
        return new SickLeaveDto(s.Id, s.EmployeeId, null, null, fullName, teamLead,
            s.FirstDay.ToString("yyyy-MM-dd"), s.LastDay.ToString("yyyy-MM-dd"),
            s.DurationDays, s.LeaveType, s.ChildName, s.Comments, s.SourceSheet);
    }

    /// <summary>Working days (Mon–Fri minus the employee's public holidays) of a sick-leave
    /// period — the same WorkingDays.Count the AL work-day calculation uses.</summary>
    public async Task<int> ComputeDurationDaysAsync(string? employeeId, DateOnly from, DateOnly to)
    {
        var emp = employeeId != null ? await _db.Employees.FirstOrDefaultAsync(e => e.EmployeeId == employeeId) : null;
        var country = await DetermineCountryAsync(emp?.FullName);
        var holidays = await _db.PublicHolidays
            .Where(h => h.HolidayDate >= from && h.HolidayDate <= to)
            .ToListAsync();
        return WorkingDays.Count(holidays, country, emp?.Bundesland, from, to);
    }

    // Same country rule as VacationService.DetermineCountryAsync: NL when the employee has
    // an active WIC assignment on an NL location, DE otherwise.
    private async Task<string> DetermineCountryAsync(string? fullName)
    {
        if (string.IsNullOrEmpty(fullName)) return "DE";
        var nl = await _db.WicAgentAssignments
            .Where(a => a.EmployeeName == fullName && a.IsActive)
            .AnyAsync(a => a.LocationCode.StartsWith("NL"));
        return nl ? "NL" : "DE";
    }

    /// <summary>Per-employee DISTINCT working days across their sick-leave periods in
    /// [from, to] — overlapping spells are counted once (used for the Sick Leave tab TOTAL DAYS).</summary>
    private async Task<Dictionary<string, int>> ComputeDistinctWorkingDaysAsync(List<string> empIds, DateOnly from, DateOnly to)
    {
        var result = new Dictionary<string, int>();
        if (empIds.Count == 0) return result;

        var leaves = (await _db.SickLeaves
                .Where(s => s.EmployeeId != null && empIds.Contains(s.EmployeeId)
                         && s.FirstDay <= to && s.LastDay >= from)
                .ToListAsync())
            .Where(s => SickLeaveTypes.Any(t => string.Equals(s.LeaveType, t, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (leaves.Count == 0) return result;

        var emps = await _db.Employees.Where(e => empIds.Contains(e.EmployeeId)).ToDictionaryAsync(e => e.EmployeeId, e => e);
        var nlNames = (await _db.WicAgentAssignments
                .Where(a => a.IsActive && a.LocationCode.StartsWith("NL"))
                .Select(a => a.EmployeeName).ToListAsync())
            .Where(n => n != null).ToHashSet();
        var holidays = await _db.PublicHolidays.Where(h => h.HolidayDate >= from && h.HolidayDate <= to).ToListAsync();

        foreach (var g in leaves.GroupBy(s => s.EmployeeId))
        {
            var empId = g.Key;
            if (empId == null || !emps.TryGetValue(empId, out var emp)) continue;
            var country = emp.FullName != null && nlNames.Contains(emp.FullName) ? "NL" : "DE";
            var periods = g.Select(s => (
                From: s.FirstDay < from ? from : s.FirstDay,
                To:   s.LastDay > to ? to : s.LastDay
            )).ToList();
            result[empId] = WorkingDays.DistinctCount(periods, holidays, country, emp.Bundesland);
        }
        return result;
    }

    // ── Shift Plan SL → register (2026-11-09) ──────────────────────────────────
    // Sick leave is one thing wherever it is entered. A manual /shifts cell edit
    // that sets a day to SL (or moves it off SL) keeps the SickLeaves register in
    // step, because the register is the single source for SL counting. This writes
    // the register DIRECTLY — never through ShiftSyncService — so a cell edit cannot
    // re-trigger the SickLeave→Shift sync and there is no loop. ShiftEntries are
    // never touched here; only SickLeaves rows are added/extended/shortened/split.
    public async Task SyncSickLeaveFromShiftPlanAsync(string employeeId, DateOnly shiftDate, bool becameSick, string? actor = null)
    {
        if (becameSick)
        {
            var covering = await _db.SickLeaves.FirstOrDefaultAsync(s =>
                s.EmployeeId == employeeId && s.FirstDay <= shiftDate && s.LastDay >= shiftDate);
            if (covering != null) return; // already covered — nothing to do

            var prev = PreviousWorkday(shiftDate);
            var next = NextWorkday(shiftDate);

            var before = await _db.SickLeaves.FirstOrDefaultAsync(s =>
                s.EmployeeId == employeeId && s.LastDay == prev);
            if (before != null)
            {
                before.LastDay = shiftDate;
                before.DurationDays = await ComputeDurationDaysAsync(employeeId, before.FirstDay, shiftDate);
                _changeLog.Append("SickLeave", before.Id, before.EmployeeId, FullNameOf(before),
                    before.FirstDay, before.LastDay, "updated", actor);
            }
            else
            {
                var after = await _db.SickLeaves.FirstOrDefaultAsync(s =>
                    s.EmployeeId == employeeId && s.FirstDay == next);
                if (after != null)
                {
                    after.FirstDay = shiftDate;
                    after.DurationDays = await ComputeDurationDaysAsync(employeeId, shiftDate, after.LastDay);
                    _changeLog.Append("SickLeave", after.Id, after.EmployeeId, FullNameOf(after),
                        after.FirstDay, after.LastDay, "updated", actor);
                }
                else
                {
                    var emp = await _db.Employees.FirstOrDefaultAsync(e => e.EmployeeId == employeeId);
                    var entry = new SickLeaveModel
                    {
                        EmployeeId   = employeeId,
                        FirstName    = emp?.FirstName,
                        LastName     = emp?.LastName,
                        TeamLeadName = emp?.TeamLeadName,
                        FirstDay     = shiftDate,
                        LastDay      = shiftDate,
                        DurationDays = 1,
                        LeaveType    = "Self",
                        SourceSheet  = "SHIFTPLAN",
                        CreatedAt    = DateTime.UtcNow,
                    };
                    _db.SickLeaves.Add(entry);
                    // LeaveId is 0 until the caller's SaveChanges assigns the row Id; the
                    // change-log tab shows the employee + period, not LeaveId, so that is fine.
                    _changeLog.Append("SickLeave", entry.Id, entry.EmployeeId, FullNameOf(entry),
                        entry.FirstDay, entry.LastDay, "created", actor);
                }
            }
        }
        else
        {
            var row = await _db.SickLeaves.FirstOrDefaultAsync(s =>
                s.EmployeeId == employeeId && s.FirstDay <= shiftDate && s.LastDay >= shiftDate);
            if (row == null) return; // not covered — nothing to do

            if (row.FirstDay == shiftDate && row.LastDay == shiftDate)
            {
                _changeLog.Append("SickLeave", row.Id, row.EmployeeId, FullNameOf(row),
                    row.FirstDay, row.LastDay, "deleted", actor);
                _db.SickLeaves.Remove(row);
            }
            else if (shiftDate == row.FirstDay)
            {
                row.FirstDay = NextWorkday(shiftDate);
                row.DurationDays = await ComputeDurationDaysAsync(employeeId, row.FirstDay, row.LastDay);
                _changeLog.Append("SickLeave", row.Id, row.EmployeeId, FullNameOf(row),
                    row.FirstDay, row.LastDay, "updated", actor);
            }
            else if (shiftDate == row.LastDay)
            {
                row.LastDay = PreviousWorkday(shiftDate);
                row.DurationDays = await ComputeDurationDaysAsync(employeeId, row.FirstDay, row.LastDay);
                _changeLog.Append("SickLeave", row.Id, row.EmployeeId, FullNameOf(row),
                    row.FirstDay, row.LastDay, "updated", actor);
            }
            else
            {
                // The day is in the middle of a spell: split it around that day.
                var leftEnd    = PreviousWorkday(shiftDate);
                var rightStart = NextWorkday(shiftDate);
                var originalEnd = row.LastDay;
                row.LastDay = leftEnd;
                row.DurationDays = await ComputeDurationDaysAsync(employeeId, row.FirstDay, leftEnd);
                _changeLog.Append("SickLeave", row.Id, row.EmployeeId, FullNameOf(row),
                    row.FirstDay, row.LastDay, "updated", actor);
                var right = new SickLeaveModel
                {
                    EmployeeId   = row.EmployeeId,
                    FirstName    = row.FirstName,
                    LastName     = row.LastName,
                    TeamLeadName = row.TeamLeadName,
                    FirstDay     = rightStart,
                    LastDay      = originalEnd,
                    DurationDays = await ComputeDurationDaysAsync(employeeId, rightStart, originalEnd),
                    LeaveType    = row.LeaveType,
                    SourceSheet  = row.SourceSheet,
                    CreatedAt    = DateTime.UtcNow,
                };
                _db.SickLeaves.Add(right);
                // LeaveId is 0 until the caller's SaveChanges assigns the row Id (see above).
                _changeLog.Append("SickLeave", right.Id, right.EmployeeId, FullNameOf(right),
                    right.FirstDay, right.LastDay, "created", actor);
            }
        }
    }

    private static bool IsWeekend(DateOnly d) =>
        d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday;

    private static DateOnly PreviousWorkday(DateOnly d) { d = d.AddDays(-1); while (IsWeekend(d)) d = d.AddDays(-1); return d; }
    private static DateOnly NextWorkday(DateOnly d)     { d = d.AddDays(1);  while (IsWeekend(d)) d = d.AddDays(1);  return d; }

    public async Task<CreateSickLeaveResult> CreateAsync(CreateSickLeaveRequest req, string actor, string sourceSheet = "UI")
    {
        if (!DateOnly.TryParse(req.StartDate, out var start)) return new CreateSickLeaveResult(null, "Ungültiges Datumsformat (erwartet yyyy-MM-dd). / Invalid date format (expected yyyy-MM-dd).");
        if (!DateOnly.TryParse(req.EndDate,   out var end))   return new CreateSickLeaveResult(null, "Ungültiges Datumsformat (erwartet yyyy-MM-dd). / Invalid date format (expected yyyy-MM-dd).");
        var leaveType = string.IsNullOrWhiteSpace(req.Type) ? "Self" : req.Type.Trim();
        if (!IsValidLeaveType(leaveType))
            return new CreateSickLeaveResult(null, "Annual leave must be entered under Vacations.");
        var emp = req.EmployeeId != null ? await _db.Employees.FirstOrDefaultAsync(e => e.EmployeeId == req.EmployeeId) : null;

        if (req.EmployeeId != null)
        {
            var duplicate = await _db.SickLeaves.FirstOrDefaultAsync(s =>
                s.EmployeeId == req.EmployeeId && s.FirstDay == start && s.LastDay == end);
            if (duplicate != null) return new CreateSickLeaveResult(new SickLeaveDto(duplicate.Id, duplicate.EmployeeId, duplicate.FirstName, duplicate.LastName,
                ((duplicate.FirstName ?? "") + " " + (duplicate.LastName ?? "")).Trim(),
                duplicate.TeamLeadName, duplicate.FirstDay.ToString("yyyy-MM-dd"), duplicate.LastDay.ToString("yyyy-MM-dd"),
                duplicate.DurationDays, duplicate.LeaveType, duplicate.ChildName, duplicate.Comments, duplicate.SourceSheet), null);

            // Block any new SL whose date range overlaps an existing SL for the same employee.
            var conflict = await _db.SickLeaves.FirstOrDefaultAsync(s =>
                s.EmployeeId == req.EmployeeId && s.FirstDay <= end && s.LastDay >= start);
            if (conflict != null)
            {
                var conflictEnd = conflict.LastDay.Year >= 2099 ? "offen / open-ended" : conflict.LastDay.ToString("dd.MM.yyyy");
                return new CreateSickLeaveResult(null,
                    $"Überlappung mit bestehender Krankmeldung (ID {conflict.Id}: {conflict.FirstDay:dd.MM.yyyy} – {conflictEnd}). Bitte bestehenden Eintrag zuerst prüfen. / Overlaps existing sick leave record (ID {conflict.Id}: {conflict.FirstDay:dd.MM.yyyy} – {conflictEnd}).");
            }

            // AL and SL must never be merged into one entry. Reject if any day in the
            // near-term start of this SL is covered by a Vacation (AL) record.
            // Use a 14-day window so open-ended SL (end=2099-12-31) doesn't block
            // distant future vacations that are separate records, not a merge.
            var guardEnd = end > start.AddDays(14) ? start.AddDays(14) : end;
            var hasVacationOverlap = await _db.Vacations.AnyAsync(v =>
                v.EmployeeId == req.EmployeeId && v.FirstDay <= guardEnd && v.LastDay >= start);
            if (hasVacationOverlap) return new CreateSickLeaveResult(null, "Überlappung mit einer Urlaubsmeldung. / Overlaps an existing vacation record.");
        }

        var entry = new SickLeaveModel
        {
            EmployeeId   = req.EmployeeId,
            FirstName    = emp?.FirstName    ?? req.FirstName,
            LastName     = emp?.LastName     ?? req.LastName,
            TeamLeadName = emp?.TeamLeadName,
            FirstDay     = start,
            LastDay      = end,
            DurationDays = await ComputeDurationDaysAsync(req.EmployeeId, start, end),
            LeaveType    = leaveType,
            ChildName    = req.ChildName,
            Comments     = req.Notes,
            SourceSheet  = sourceSheet,
            CreatedBy    = actor,
            ModifiedBy   = actor,
            ModifiedAt   = DateTime.UtcNow,
        };
        CreateSickLeaveResult? strategyError = null;
        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () => {
            await using var tx = await _db.Database.BeginTransactionAsync();
            try {
                _db.SickLeaves.Add(entry);
                await _db.SaveChangesAsync();
                _changeLog.Append("SickLeave", entry.Id, entry.EmployeeId, FullNameOf(entry),
                    entry.FirstDay, entry.LastDay, "created", actor);
                await _shiftSync.SyncSickLeaveAsync(entry.EmployeeId ?? "", entry.FirstDay, entry.LastDay, entry.Id, actor);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            } catch (Exception ex) {
                await tx.RollbackAsync();
                _logger.LogError(ex, "CreateAsync failed for SickLeave employee {EmployeeId}", entry.EmployeeId);
                strategyError = new CreateSickLeaveResult(null, "Ein Datenbankfehler ist aufgetreten. / A database error occurred.");
            }
        });
        if (strategyError != null) return strategyError;
        return new CreateSickLeaveResult(new SickLeaveDto(entry.Id, entry.EmployeeId, entry.FirstName, entry.LastName,
            ((entry.FirstName ?? "") + " " + (entry.LastName ?? "")).Trim(),
            entry.TeamLeadName, entry.FirstDay.ToString("yyyy-MM-dd"), entry.LastDay.ToString("yyyy-MM-dd"),
            entry.DurationDays, entry.LeaveType, entry.ChildName, entry.Comments, entry.SourceSheet), null);
    }

    public async Task<PatchSickLeaveResult> PatchAsync(int id, PatchSickLeaveRequest req, string actor)
    {
        var entry = await _db.SickLeaves.FindAsync(id);
        if (entry == null) return new PatchSickLeaveResult(null, null, NotFound: true);

        if (req.Type != null && !IsValidLeaveType(req.Type.Trim()))
            return new PatchSickLeaveResult(null, "Annual leave must be entered under Vacations.", BadRequest: true);

        // Compute the effective date range after the patch, without modifying entry yet
        var effectiveStart = req.StartDate != null && DateOnly.TryParse(req.StartDate, out var ps) ? ps : entry.FirstDay;
        var effectiveEnd   = req.EndDate   != null && DateOnly.TryParse(req.EndDate,   out var pe) ? pe : entry.LastDay;

        // Overlap check only when dates are actually changing and EmployeeId is known
        if (entry.EmployeeId != null && (effectiveStart != entry.FirstDay || effectiveEnd != entry.LastDay))
        {
            var conflict = await _db.SickLeaves.FirstOrDefaultAsync(s =>
                s.Id != id &&
                s.EmployeeId == entry.EmployeeId &&
                s.FirstDay <= effectiveEnd &&
                s.LastDay  >= effectiveStart);
            if (conflict != null)
            {
                var conflictEnd = conflict.LastDay.Year >= 2099
                    ? "offen / open-ended"
                    : conflict.LastDay.ToString("dd.MM.yyyy");
                return new PatchSickLeaveResult(null,
                    $"Überlappung mit bestehender Krankmeldung (ID {conflict.Id}: {conflict.FirstDay:dd.MM.yyyy} – {conflictEnd}). Bitte bestehenden Eintrag zuerst prüfen. / Overlaps existing sick leave record (ID {conflict.Id}: {conflict.FirstDay:dd.MM.yyyy} – {conflictEnd}).");
            }
        }

        var oldFrom = entry.FirstDay;
        var oldTo   = entry.LastDay;
        if (req.EndDate   != null && DateOnly.TryParse(req.EndDate,   out var newEnd))   { entry.LastDay  = newEnd; }
        if (req.StartDate != null && DateOnly.TryParse(req.StartDate, out var newStart)) { entry.FirstDay = newStart; }
        entry.DurationDays = await ComputeDurationDaysAsync(entry.EmployeeId, entry.FirstDay, entry.LastDay);
        if (req.Type      != null) entry.LeaveType = req.Type;
        if (req.Notes     != null) entry.Comments  = req.Notes;
        entry.ModifiedBy = actor;
        entry.ModifiedAt = DateTime.UtcNow;
        PatchSickLeaveResult? strategyError = null;
        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () => {
            await using var tx = await _db.Database.BeginTransactionAsync();
            try {
                await _db.SaveChangesAsync();
                _changeLog.Append("SickLeave", entry.Id, entry.EmployeeId, FullNameOf(entry),
                    entry.FirstDay, entry.LastDay, "updated", actor);
                await _shiftSync.RevertSickLeaveAsync(entry.EmployeeId ?? "", oldFrom, oldTo, entry.Id, actor);
                await _shiftSync.SyncSickLeaveAsync(entry.EmployeeId ?? "", entry.FirstDay, entry.LastDay, entry.Id, actor);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            } catch (Exception ex) {
                await tx.RollbackAsync();
                _logger.LogError(ex, "PatchAsync failed for SickLeave {Id}", id);
                strategyError = new PatchSickLeaveResult(null, "Ein Datenbankfehler ist aufgetreten. / A database error occurred.");
            }
        });
        if (strategyError != null) return strategyError;
        return new PatchSickLeaveResult(new SickLeaveDto(entry.Id, entry.EmployeeId, entry.FirstName, entry.LastName,
            ((entry.FirstName ?? "") + " " + (entry.LastName ?? "")).Trim(),
            entry.TeamLeadName, entry.FirstDay.ToString("yyyy-MM-dd"), entry.LastDay.ToString("yyyy-MM-dd"),
            entry.DurationDays, entry.LeaveType, entry.ChildName, entry.Comments, entry.SourceSheet), null);
    }

    public async Task<bool> ResyncAsync(int id, string actor)
    {
        var entry = await _db.SickLeaves.FindAsync(id);
        if (entry == null || entry.EmployeeId == null) return false;
        await _shiftSync.SyncSickLeaveAsync(entry.EmployeeId, entry.FirstDay, entry.LastDay, entry.Id, actor);
        return true;
    }

    public async Task<bool> DeleteAsync(int id, string actor)
    {
        var entry = await _db.SickLeaves.FindAsync(id);
        if (entry == null) return false;
        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () => {
            await using var tx = await _db.Database.BeginTransactionAsync();
            try {
                _changeLog.Append("SickLeave", entry.Id, entry.EmployeeId, FullNameOf(entry),
                    entry.FirstDay, entry.LastDay, "deleted", actor);
                _db.SickLeaves.Remove(entry);
                await _db.SaveChangesAsync();
                if (entry.EmployeeId != null)
                    await _shiftSync.RevertSickLeaveAsync(entry.EmployeeId, entry.FirstDay, entry.LastDay, entry.Id, actor);
                await tx.CommitAsync();
            } catch (Exception ex) {
                await tx.RollbackAsync();
                _logger.LogError(ex, "DeleteAsync failed for SickLeave {Id}", id);
                throw;
            }
        });
        return true;
    }

    public async Task<int> EndActiveAsync(string employeeId, string actor)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var active = await _db.SickLeaves
            .Where(s => s.EmployeeId == employeeId && s.FirstDay <= today && s.LastDay >= today)
            .ToListAsync();
        var snapshot = active.Select(s => (s.Id, s.FirstDay, OldLastDay: s.LastDay)).ToList();
        foreach (var sl in active)
        {
            sl.LastDay = today;
            sl.DurationDays = await ComputeDurationDaysAsync(sl.EmployeeId, sl.FirstDay, today);
            sl.ModifiedBy = actor;
            sl.ModifiedAt = DateTime.UtcNow;
        }
        if (active.Count > 0)
        {
            foreach (var sl in active)
                _changeLog.Append("SickLeave", sl.Id, sl.EmployeeId, FullNameOf(sl),
                    sl.FirstDay, today, "updated", actor);
            await _db.SaveChangesAsync();
        }
        foreach (var (id, firstDay, oldLastDay) in snapshot)
        {
            await _shiftSync.RevertSickLeaveAsync(employeeId, firstDay, oldLastDay, id, actor);
            await _shiftSync.SyncSickLeaveAsync(employeeId, firstDay, today, id, actor);
        }
        return active.Count;
    }

    public async Task<byte[]> ExportToExcelAsync(string? from, string? to)
    {
        var rows = await GetSickLeavesAsync(from, to, null, null, null);
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Sick Leave");
        var headers = new[] { "Employee ID", "First Name", "Last Name", "Team Lead", "First Day", "Last Day", "Duration (Days)", "Type", "Child Name", "Comments", "Source Sheet" };
        for (var i = 0; i < headers.Length; i++)
        {
            ws.Cell(1, i + 1).Value = headers[i];
            ws.Cell(1, i + 1).Style.Font.Bold = true;
            ws.Cell(1, i + 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#b91c1c");
            ws.Cell(1, i + 1).Style.Font.FontColor = XLColor.White;
        }
        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r]; var er = r + 2;
            ws.Cell(er, 1).Value  = row.EmployeeId ?? "";
            ws.Cell(er, 2).Value  = row.FirstName ?? "";
            ws.Cell(er, 3).Value  = row.LastName ?? "";
            ws.Cell(er, 4).Value  = row.TeamLeadName ?? "";
            ws.Cell(er, 5).Value  = row.FirstDay;
            ws.Cell(er, 6).Value  = row.LastDay;
            ws.Cell(er, 7).Value  = row.DurationDays ?? 0;
            ws.Cell(er, 8).Value  = row.LeaveType ?? "";
            ws.Cell(er, 9).Value  = row.ChildName ?? "";
            ws.Cell(er, 10).Value = row.Comments ?? "";
            ws.Cell(er, 11).Value = row.SourceSheet ?? "";
            if (row.DurationDays > 30)
                ws.Row(er).Style.Fill.BackgroundColor = XLColor.FromHtml("#fee2e2");
            else if (row.DurationDays >= 14)
                ws.Row(er).Style.Fill.BackgroundColor = XLColor.FromHtml("#ffedd5");
            else if (row.DurationDays >= 7)
                ws.Row(er).Style.Fill.BackgroundColor = XLColor.FromHtml("#fef9c3");
        }
        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }
}

public static class SickLeaveEndpointMapper
{
    public static void MapSickLeaveEndpoints(this WebApplication app)
    {
        var grp = app.MapGroup("/api/sickleave").WithTags("SickLeave");

        grp.MapGet("/", async (string? from, string? to, string? teamLead, string? type, bool? activeOnly, SickLeaveService svc) =>
            Results.Ok(await svc.GetSickLeavesAsync(from, to, teamLead, type, activeOnly)));

        grp.MapGet("/active", async (string? date, SickLeaveService svc) =>
        {
            var d = date != null && DateOnly.TryParse(date, out var pd) ? pd : DateOnly.FromDateTime(DateTime.Today);
            return Results.Ok(await svc.GetActiveOnDateAsync(d));
        });

        grp.MapGet("/stats", async (string? from, string? to, SickLeaveService svc) =>
            Results.Ok(await svc.GetStatsAsync(from, to)));

        static string ResolveActor(HttpContext ctx) =>
            ctx.User.FindFirst(AuthClaims.Kid)?.Value is { Length: > 0 and <= 100 } kid ? kid : "UI-MANUAL";

        // Change log (audit) — DEV/RTM only, like the resync endpoint below.
        grp.MapGet("/changelog", async (string? from, string? to, string? user, LeaveChangeLogService log, HttpContext ctx) =>
        {
            if (ctx.User.Identity?.IsAuthenticated != true)
                return Results.Json(new { error = "Authentication required" }, statusCode: 401);
            var role = ctx.User.FindFirst(AuthClaims.Role)?.Value;
            if (role is not (AppRoles.Dev or AppRoles.Rtm))
                return Results.Json(new { error = "Forbidden" }, statusCode: 403);
            var f = from != null && DateOnly.TryParse(from, out var fd) ? fd : (DateOnly?)null;
            var t = to   != null && DateOnly.TryParse(to,   out var td) ? td : (DateOnly?)null;
            return Results.Ok(await log.GetAsync("SickLeave", f, t, user));
        });

        grp.MapGet("/changelog/users", async (LeaveChangeLogService log, HttpContext ctx) =>
        {
            if (ctx.User.Identity?.IsAuthenticated != true)
                return Results.Json(new { error = "Authentication required" }, statusCode: 401);
            var role = ctx.User.FindFirst(AuthClaims.Role)?.Value;
            if (role is not (AppRoles.Dev or AppRoles.Rtm))
                return Results.Json(new { error = "Forbidden" }, statusCode: 403);
            return Results.Ok(await log.GetUsersAsync("SickLeave"));
        });

        grp.MapGet("/working-days", async (string employeeId, string from, string to, SickLeaveService svc) =>
        {
            if (!DateOnly.TryParse(from, out var f) || !DateOnly.TryParse(to, out var t) || t < f)
                return Results.BadRequest(new { error = "Invalid date range." });
            var days = await svc.ComputeDurationDaysAsync(employeeId, f, t);
            return Results.Ok(new { workingDays = days });
        });

        grp.MapPost("/", async (CreateSickLeaveRequest req, SickLeaveService svc, HttpContext ctx) =>
        {
            var r = await svc.CreateAsync(req, ResolveActor(ctx));
            if (r.Dto != null) return Results.Created($"/api/sickleave/{r.Dto.Id}", r.Dto);
            return Results.BadRequest(new { error = r.Error });
        });

        grp.MapPost("/end-active/{employeeId}", async (string employeeId, SickLeaveService svc, HttpContext ctx) =>
        {
            var closed = await svc.EndActiveAsync(employeeId, ResolveActor(ctx));
            return Results.Ok(new { closed });
        });

        grp.MapPost("/{id:int}/resync", async (int id, SickLeaveService svc, HttpContext ctx) =>
        {
            if (ctx.User.Identity?.IsAuthenticated != true)
                return Results.Json(new { error = "Authentication required" }, statusCode: 401);
            var role = ctx.User.FindFirst(AuthClaims.Role)?.Value;
            if (role is not (AppRoles.Dev or AppRoles.Rtm))
                return Results.Json(new { error = "Forbidden" }, statusCode: 403);
            var actor = ctx.User.FindFirst(AuthClaims.Kid)?.Value;
            if (string.IsNullOrWhiteSpace(actor) || actor.Length > 100)
                return Results.Json(new { error = "Forbidden" }, statusCode: 403);
            var ok = await svc.ResyncAsync(id, actor);
            return ok ? Results.Ok(new { resynced = true }) : Results.NotFound();
        });

        grp.MapPatch("/{id:int}", async (int id, PatchSickLeaveRequest req, SickLeaveService svc, HttpContext ctx) =>
        {
            var result = await svc.PatchAsync(id, req, ResolveActor(ctx));
            if (result.NotFound) return Results.NotFound();
            if (result.Error != null)
                return result.BadRequest
                    ? Results.BadRequest(new { error = result.Error })
                    : Results.Conflict(new { error = result.Error });
            return Results.Ok(result.Dto);
        });

        grp.MapDelete("/{id:int}", async (int id, SickLeaveService svc, HttpContext ctx) =>
        {
            var ok = await svc.DeleteAsync(id, ResolveActor(ctx));
            return ok ? Results.NoContent() : Results.NotFound();
        });

        grp.MapGet("/download", async (string? from, string? to, SickLeaveService svc, HttpContext ctx) =>
        {
            var bytes = await svc.ExportToExcelAsync(from, to);
            var filename = $"SickLeave_{DateTime.Today:yyyy-MM-dd}.xlsx";
            ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{filename}\"";
            return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        });
    }
}

