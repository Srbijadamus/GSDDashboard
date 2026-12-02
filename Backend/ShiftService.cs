using ClosedXML.Excel;
using GSDDashboard.API.Data;
using GSDDashboard.API.Data.Models;
using GSDDashboard.API.Modules.Auth;
using GSDDashboard.API.Modules.SickLeave;
using GSDDashboard.API.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace GSDDashboard.API.Modules.Shifts;

public record ShiftRowDto(
    int Id,
    string EmployeeId,
    string? FullName,
    string? Engagement,
    string? PrimaryRole,
    string? SecondaryRole,
    string? TeamLeadName,
    DateOnly ShiftDate,
    string ShiftType,
    string? ShiftStart,
    string? ShiftEnd,
    bool IsWicDuty,
    string? RawValue,
    string? AgentTask,
    string? LocationId,
    string? AssignmentStatus,
    string? EffectiveTask,
    // The employee's ShiftPattern resolved to times (ShiftPatterns.DefaultTimes).
    // Resolved here the same way EffectiveTask is, so the Shift Plan does not have
    // to carry a second copy of the pattern-to-hours table. Null when the employee
    // has no pattern, or the pattern implies no hour (BACKUP) — the caller then
    // uses its own default.
    string? PatternStart = null,
    string? PatternEnd = null
);

// Task badge values selectable on the Shift Plan (ShiftEntries.AgentTask, WORKING shifts only).
// "WIC"/"VWIC"/"Voice"/"Backlog" are role-independent office tasks; the role-named tasks
// (Dispatcher/SME/SSP) were added because those roles do not take Voice calls and must not
// default to "Voice" — see PROJECT_BLUEPRINT / BLUEPRINT_LOGIC "Coverage per hour" section.
public static class AgentTasks
{
    public static readonly string[] All = { "WIC", "VWIC", "Voice", "Backlog", "Dispatcher", "SME", "SSP" };

    // Roles whose PrimaryRole maps 1:1 to a Task of the same name. Only these roles get an
    // automatic default task; every other role (Chat, Chat CRO, Trainer, Booking Tool, Bulk PWs, ...)
    // has no default and stays untasked until a team lead sets one manually.
    private static readonly Dictionary<string, string> RoleDefaultTask = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Voice"]      = "Voice",
        ["VWIC"]       = "VWIC",
        ["WIC"]        = "WIC",
        ["Dispatcher"] = "Dispatcher",
        ["SME"]        = "SME",
        ["SSP"]        = "SSP",
    };

    // Default = the task matching the agent's role, if one exists; otherwise no task.
    // Never defaults to "Voice" unless the role actually is Voice.
    public static string? DefaultFor(string? primaryRole) =>
        primaryRole != null && RoleDefaultTask.TryGetValue(primaryRole, out var t) ? t : null;

    public static string? Resolve(string? agentTask, string? primaryRole) =>
        agentTask ?? DefaultFor(primaryRole);

    public static bool IsValid(string? task) =>
        task == null || All.Contains(task, StringComparer.OrdinalIgnoreCase);

    // Everything AgentTask may legitimately hold WITHOUT naming a WIC centre: the seven
    // task badges plus "GSD" (written by POST /api/wic/move-to-gsd; a domain term, not
    // in All because it is not selectable as a badge in the Shifts grid). AgentTask has
    // two incompatible uses on one NVARCHAR(20) column — task badge on WORKING rows,
    // truncated centre DisplayName on WIC_DUTY rows — and this is how a reader tells
    // the two apart without needing the WicLocations table. List (not array) so EF Core
    // can translate Contains to a SQL IN clause.
    public static readonly List<string> NonLocationValues =
        All.Concat(new[] { "GSD" }).ToList();

    /// <summary>True when the value is a task badge (or "GSD") rather than a centre name.</summary>
    public static bool IsNonLocationValue(string? task) =>
        task != null && NonLocationValues.Contains(task, StringComparer.OrdinalIgnoreCase);
}

public record ShiftFilterParams(
    string? From,
    string? To,
    string? TeamLead,
    string? Role,
    string? Engagement,
    string? ShiftType
);

public record ShiftValidateRequest(int ShiftId, string ShiftType, string? ShiftStart, string? ShiftEnd);
public record ShiftUpdateDto(
    string? ShiftType,
    string? ShiftStart,
    string? ShiftEnd,
    string? AgentTask,
    string? LocationId,
    string? AssignmentStatus
);
public record AssignShiftDto(string EmployeeId, string ShiftDate, string ShiftType, string? ShiftStart, string? ShiftEnd);
public record AssignShiftResult(ShiftRowDto? Row, string? DuplicateError, string? Warning = null);
public record ShiftUpdateResult(ShiftRowDto? Row, string? Error, string? Warning = null);
public record SwapShiftDto(string NewEmployeeId);

public class ShiftService
{
    private readonly GSDContext _db;
    private readonly IConfiguration _config;
    private readonly SickLeaveService _sickLeave;
    public ShiftService(GSDContext db, IConfiguration config, SickLeaveService sickLeave)
    { _db = db; _config = config; _sickLeave = sickLeave; }

    /// <summary>
    /// The Shift Plan is a roster of PEOPLE, not of shift rows. It starts from every
    /// active Employees row and LEFT-JOINs its ShiftEntries in the window, so an active
    /// employee is a visible row even when no shift has been planned for them yet.
    ///
    /// Before 2026-10-15 the list was an INNER JOIN (ShiftEntries x Employees), so an
    /// employee existed in the plan only as long as one of their rows fell inside the
    /// requested dates. A newly created employee therefore vanished as soon as their
    /// first (and only) row fell out of the default window - the live case of employee
    /// 9128154, created 2026-10-14 with one row on that day, missing from the plan on
    /// 2026-10-15 although Employees.IsActive was 1 and /api/employees returned them.
    ///
    /// An employee with no row in the window gets exactly one placeholder row: Id 0,
    /// ShiftType EMPTY, no times, dated `from`. That is the same shape the Shift Plan
    /// grid already builds locally for a day without a row (`!shift.id` => assign),
    /// and the Excel export prints it as a blank cell. Filters (team lead, role,
    /// engagement) still select employees; the shift-type filter still selects ROWS, so
    /// "WIC_DUTY only" keeps its old meaning and drops an employee without such a row.
    /// </summary>
    public async Task<List<ShiftRowDto>> GetShiftsAsync(ShiftFilterParams f)
    {
        var from = f.From != null && DateOnly.TryParse(f.From, out var fd) ? fd : DateOnly.FromDateTime(DateTime.Today);
        var to   = f.To   != null && DateOnly.TryParse(f.To,   out var td) ? td : from;

        var employees = _db.Employees.Where(e => e.IsActive);
        if (!string.IsNullOrWhiteSpace(f.TeamLead))
            employees = employees.Where(e => e.TeamLeadName == f.TeamLead);
        if (!string.IsNullOrWhiteSpace(f.Role))
            employees = employees.Where(e => e.PrimaryRole == f.Role);
        if (!string.IsNullOrWhiteSpace(f.Engagement))
            employees = employees.Where(e => e.Engagement == f.Engagement);

        // The plan must not carry an agent who had already left BEFORE the window opens.
        // Same ONE rule as every candidate list (SubstituteEligibility.HasLeft): an inactive
        // Employees row, or a RESIGNED ShiftEntries row dated before the window's first day.
        // An agent who leaves INSIDE the window stays a plan row: the days before the exit are
        // still real work, and the RESIGNED rows from the exit day onwards are shown exactly
        // as before. IsOnDemand agents are untouched and keep their place.
        var resignedRows = await _db.ShiftEntries
            .Where(s => s.ShiftType == SubstituteEligibility.Resigned && s.ShiftDate < from)
            .ToListAsync();
        var resignedFrom = SubstituteEligibility.EarliestResignedByEmployee(resignedRows);
        // Materialised before the shared predicate: HasLeft reads the in-memory dictionary,
        // so the filter runs here rather than as a translation of it. The query above already
        // restricts the dictionary to dates before `from`, so HasLeft(e, from) means "resigned
        // strictly before the first shown day" — a RESIGNED row ON `from` is inside the window.
        var employeeList = (await employees.ToListAsync())
            .Where(e => !SubstituteEligibility.HasLeft(e, from, resignedFrom))
            .ToList();

        // LEFT JOIN in memory (employeeList is small and the window's ShiftEntries are one
        // query): the shared predicate above already needed materialised rows, and this keeps
        // the join identical on the in-memory test provider and on SQL Server.
        var windowShifts = await _db.ShiftEntries
            .Where(s => s.ShiftDate >= from && s.ShiftDate <= to)
            .ToListAsync();
        var shiftsByEmployee = windowShifts
            .GroupBy(s => s.EmployeeId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var rows = new List<(Employee Employee, ShiftEntry? Shift)>();
        foreach (var e in employeeList)
        {
            var own = shiftsByEmployee.TryGetValue(e.EmployeeId, out var found)
                ? found
                : new List<ShiftEntry>();
            // A shift-type filter selects ROWS, so an employee without such a row drops out
            // exactly as before - "WIC_DUTY only" must not list everybody as a placeholder.
            // Without a filter an employee with no row gets exactly one placeholder.
            if (!string.IsNullOrWhiteSpace(f.ShiftType) && !own.Any(s => s.ShiftType == f.ShiftType))
                continue;
            rows.AddRange(own
                .Where(s => string.IsNullOrWhiteSpace(f.ShiftType) || s.ShiftType == f.ShiftType)
                .Select(s => (e, (ShiftEntry?)s)));
            if (own.Count == 0) rows.Add((e, null));
        }

        rows = rows
            .OrderBy(x => x.Employee.TeamLeadName)
            .ThenBy(x => x.Employee.FullName)
            .ThenBy(x => x.Shift?.ShiftDate)
            .ToList();

        return rows.Select(x =>
        {
            var e = x.Employee;
            var s = x.Shift;
            if (s == null)
            {
                var pattern = ShiftPatterns.DefaultTimes(e.ShiftPattern);
                return new ShiftRowDto(
                    0, e.EmployeeId, e.FullName ?? e.EmployeeId, e.Engagement, e.PrimaryRole,
                    e.SecondaryRole, e.TeamLeadName, from, ShiftTypes.Empty, null, null,
                    false, null, null, null, null, null, pattern.Start, pattern.End);
            }
            return new ShiftRowDto(
                s.Id, e.EmployeeId, e.FullName ?? e.EmployeeId, e.Engagement, e.PrimaryRole,
                e.SecondaryRole, e.TeamLeadName, s.ShiftDate, s.ShiftType, s.ShiftStart,
                s.ShiftEnd, s.IsWicDuty, s.RawValue, s.AgentTask, s.LocationId,
                s.AssignmentStatus,
                AgentTasks.Resolve(s.AgentTask, e.PrimaryRole),
                ShiftPatterns.DefaultTimes(e.ShiftPattern).Start,
                ShiftPatterns.DefaultTimes(e.ShiftPattern).End);
        }).ToList();
    }

    public async Task<List<ShiftRowDto>> GetWorkingTodayAsync(DateOnly date)
    {
        var rows = await _db.ShiftEntries
            .Where(s => s.ShiftDate == date && s.ShiftType == ShiftTypes.Working)
            .Join(_db.Employees,
                  s => s.EmployeeId,
                  e => e.EmployeeId,
                  (s, e) => new { Shift = s, Employee = e })
            .Where(x => x.Employee.IsActive)
            .OrderBy(x => x.Employee.PrimaryRole)
            .ThenBy(x => x.Employee.FullName)
            .ToListAsync();

        return rows.Select(x => new ShiftRowDto(
            x.Shift.Id,
            x.Employee.EmployeeId,
            x.Employee.FullName ?? x.Employee.EmployeeId,
            x.Employee.Engagement,
            x.Employee.PrimaryRole,
            x.Employee.SecondaryRole,
            x.Employee.TeamLeadName,
            x.Shift.ShiftDate,
            x.Shift.ShiftType,
            x.Shift.ShiftStart,
            x.Shift.ShiftEnd,
            x.Shift.IsWicDuty,
            x.Shift.RawValue,
            x.Shift.AgentTask,
            x.Shift.LocationId,
            x.Shift.AssignmentStatus,
            AgentTasks.Resolve(x.Shift.AgentTask, x.Employee.PrimaryRole)
        )).ToList();
    }

    public async Task<ShiftUpdateResult> UpdateShiftAsync(int id, ShiftUpdateDto dto, string? manualActor = null)
    {
        var shift = await _db.ShiftEntries.FindAsync(id);
        if (shift == null) return new(null, "not_found");

        if (dto.AgentTask != null && !AgentTasks.IsValid(dto.AgentTask))
            return new(null, $"Invalid task: {dto.AgentTask}");
        if (manualActor == null && _db.PreserveManualShift(shift, "Shift update"))
            return new(null, "Manual shift is protected; use a human cell edit.");

        // RTM 2026-10-15 (requirement 1): setting a cell to WIC_DUTY on a HALF_AL day keeps
        // the day HALF_AL. Half annual leave is still on the row, and its ShiftStart..ShiftEnd
        // is the WORKING part the WIC duty sits on; the WIC assignment is carried by the
        // WicShiftEntries row (SyncWicDutyFromShiftPlanAsync below) exactly as for a
        // WIC_DUTY cell.
        bool halfAlWicRequest = string.Equals(dto.ShiftType, ShiftTypes.WicDuty, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(shift.ShiftType, ShiftTypes.HalfAL, StringComparison.OrdinalIgnoreCase);

        var oldType = shift.ShiftType;
        if (dto.ShiftType        != null && !halfAlWicRequest) shift.ShiftType = dto.ShiftType;
        if (dto.ShiftType        != null && !string.Equals(dto.ShiftType, ShiftTypes.WicDuty, StringComparison.OrdinalIgnoreCase)) shift.IsWicDuty = false;
        if (dto.ShiftStart       != null && !halfAlWicRequest) shift.ShiftStart = dto.ShiftStart;
        if (dto.ShiftEnd         != null && !halfAlWicRequest) shift.ShiftEnd   = dto.ShiftEnd;
        if (dto.AgentTask        != null) shift.AgentTask        = dto.AgentTask;
        if (dto.LocationId       != null) shift.LocationId       = dto.LocationId;
        if (dto.AssignmentStatus != null) shift.AssignmentStatus = dto.AssignmentStatus;

        string? wicWarning = null;
        if (manualActor != null)
        {
            // A human Shift Plan edit must land in the WIC tables too, or WIC
            // Attendance and the Overview coverage gaps keep reading the old state
            // (live 2026-10-12: a WIC_DUTY cell edit changed only ShiftEntries).
            wicWarning = await SyncWicDutyFromShiftPlanAsync(shift, dto.LocationId,
                explicitTypeChange: dto.ShiftType != null, wicDutyRequested: halfAlWicRequest);
            shift.IsWicDuty = shift.ShiftType == ShiftTypes.WicDuty;
            // MANUAL RTM cell edit: the only writer allowed to clear a stale WIC centre name
            // from AgentTask when the cell goes WIC_DUTY -> WORKING/BO (see GSDContext).
            _db.RecordManualRtmShiftEdit(shift, manualActor);

            // Sick leave is one thing wherever it is entered: a manual cell edit that
            // moves a day onto or off SL keeps the SickLeaves register in step (the
            // register is the single source for SL counting). Written directly, never
            // through ShiftSyncService, so there is no re-sync loop.
            var isNowSick = string.Equals(shift.ShiftType, ShiftTypes.SickLeave, StringComparison.OrdinalIgnoreCase);
            var wasSick   = string.Equals(oldType, ShiftTypes.SickLeave, StringComparison.OrdinalIgnoreCase);
            if (isNowSick != wasSick)
                await _sickLeave.SyncSickLeaveFromShiftPlanAsync(shift.EmployeeId, shift.ShiftDate, isNowSick, manualActor);
        }
        await _db.SaveChangesAsync();

        var emp = await _db.Employees.FirstOrDefaultAsync(e => e.EmployeeId == shift.EmployeeId);
        return new(new ShiftRowDto(
            shift.Id,
            shift.EmployeeId,
            emp?.FullName ?? shift.EmployeeId,
            emp?.Engagement, emp?.PrimaryRole, emp?.SecondaryRole, emp?.TeamLeadName,
            shift.ShiftDate, shift.ShiftType, shift.ShiftStart, shift.ShiftEnd,
            shift.IsWicDuty, shift.RawValue,
            shift.AgentTask, shift.LocationId, shift.AssignmentStatus,
            AgentTasks.Resolve(shift.AgentTask, emp?.PrimaryRole)
        ), null, wicWarning);
    }

    // Assigns a shift type for employee+date. Rejects with a DuplicateError when the
    // exact same (employee, date, type) already exists. A different type on the same day
    // is allowed — the existing row is updated (e.g. EMPTY → AL, or WORKING → SL).
    // The DB enforces one row per (employee, date) via UQ_ShiftEntries_EmpDate.
    public async Task<AssignShiftResult> AssignShiftAsync(AssignShiftDto dto, string? manualActor = null, bool allowSameTypeEdit = true)
    {
        if (!DateOnly.TryParse(dto.ShiftDate, out var date)) return new(null, null);
        if (date > DateOnly.FromDateTime(DateTime.Today).AddDays(ScheduleLimits.MaxFutureDays)) return new(null, null);

        var emp = await _db.Employees.FirstOrDefaultAsync(e => e.EmployeeId == dto.EmployeeId && e.IsActive);
        if (emp == null) return new(null, null);

        var existing = await _db.ShiftEntries.FirstOrDefaultAsync(
            s => s.EmployeeId == dto.EmployeeId && s.ShiftDate == date);
        var oldType = existing?.ShiftType;

        if (manualActor == null && _db.PreserveManualShift(existing, "Shift assignment/bulk import"))
            return new(null, "Manual shift is protected; use a human cell edit.");

        if ((manualActor == null || !allowSameTypeEdit) && existing != null && existing.ShiftType == dto.ShiftType)
        {
            var name = emp.FullName ?? dto.EmployeeId;
            return new(null, $"Already exists: {name} on {date:yyyy-MM-dd} ({dto.ShiftType})");
        }

        ShiftEntry shift;
        // Same HALF_AL rule as UpdateShiftAsync: a WIC duty on a half-AL day leaves the
        // row HALF_AL and puts the WIC assignment on the WicShiftEntries row only.
        bool halfAlWicRequest = existing != null &&
            string.Equals(dto.ShiftType, ShiftTypes.WicDuty, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(existing.ShiftType, ShiftTypes.HalfAL, StringComparison.OrdinalIgnoreCase);
        if (existing != null)
        {
            shift = existing;
            if (!halfAlWicRequest)
            {
                shift.ShiftType  = dto.ShiftType;
                shift.ShiftStart = dto.ShiftStart;
                shift.ShiftEnd   = dto.ShiftEnd;
            }
            if (dto.ShiftType != ShiftTypes.WicDuty) shift.IsWicDuty = false;
        }
        else
        {
            shift = new ShiftEntry
            {
                EmployeeId = dto.EmployeeId,
                ShiftDate  = date,
                ShiftType  = dto.ShiftType,
                ShiftStart = dto.ShiftStart,
                ShiftEnd   = dto.ShiftEnd,
            };
            _db.ShiftEntries.Add(shift);
        }
        string? wicWarning = null;
        if (manualActor != null)
        {
            // Same rule as UpdateShiftAsync: a human WIC_DUTY assignment from the
            // Shift Plan must be visible in WIC Attendance and on the Overview.
            wicWarning = await SyncWicDutyFromShiftPlanAsync(shift, null,
                explicitTypeChange: true, wicDutyRequested: halfAlWicRequest);
            shift.IsWicDuty = shift.ShiftType == ShiftTypes.WicDuty;
            // MANUAL RTM cell / Bulk RTM paste (AL/OFF/CD/NIGHT): see UpdateShiftAsync.
            _db.RecordManualRtmShiftEdit(shift, manualActor);

            // Same sick-leave register sync as UpdateShiftAsync (single source for SL).
            var isNowSick = string.Equals(shift.ShiftType, ShiftTypes.SickLeave, StringComparison.OrdinalIgnoreCase);
            var wasSick   = string.Equals(oldType, ShiftTypes.SickLeave, StringComparison.OrdinalIgnoreCase);
            if (isNowSick != wasSick)
                await _sickLeave.SyncSickLeaveFromShiftPlanAsync(shift.EmployeeId, shift.ShiftDate, isNowSick, manualActor);
        }
        await _db.SaveChangesAsync();

        return new(new ShiftRowDto(
            shift.Id, emp.EmployeeId, emp.FullName ?? emp.EmployeeId,
            emp.Engagement, emp.PrimaryRole, emp.SecondaryRole, emp.TeamLeadName,
            shift.ShiftDate, shift.ShiftType, shift.ShiftStart, shift.ShiftEnd,
            shift.IsWicDuty, shift.RawValue, shift.AgentTask, shift.LocationId, shift.AssignmentStatus,
            AgentTasks.Resolve(shift.AgentTask, emp.PrimaryRole)
        ), null, wicWarning);
    }

    /// <summary>
    /// Keeps WicShiftEntries in step with a HUMAN Shift Plan edit, so WIC Attendance
    /// and the Overview coverage gaps read the same commitment the Shift Plan shows.
    /// Before this, a WIC_DUTY cell edit changed only ShiftEntries and the WIC views
    /// never saw it — the live 2026-10-12 S60028 report ("the change in the Shift Plan
    /// was not enough and did not show up").
    ///
    ///   * cell becomes WIC_DUTY: the centre is resolved from (in order) the explicit
    ///     LocationId the Shift Plan sent, the row's own AgentTask, an already-on-site
    ///     WIC row for that employee+date, then the employee's active MAIN WIC
    ///     assignment — the same precedence the roster generator's WIC-priority rule
    ///     uses. The WIC row is created/updated on-site with the cell's times (centre
    ///     hours when the cell carries none).
    ///   * cell leaves WIC_DUTY: the day's on-site WIC rows are stood down
    ///     (IsOnSite=false) so attendance and coverage stop counting them.
    ///
    /// Returns an English warning when the cell is WIC_DUTY but no centre can be
    /// resolved, so the Shift Plan shows the exact reason instead of silently diverging.
    /// Only ever called for a human edit (manualActor != null).
    ///
    /// <paramref name="wicDutyRequested"/> is true only for the HALF_AL case (RTM
    /// 2026-10-15, requirement 1): the caller asked for WIC_DUTY but the row intentionally
    /// stays HALF_AL, so this method must still write the WIC row — from the working part
    /// the row carries, cut to the centre's window.
    ///
    /// The CENTRE A → CENTRE B move (requirement 3) is deliberately NOT implemented here:
    /// a Shift Plan cell names ONE of a day's centres and must never stand another one
    /// down (multi-centre rule, 2026-10-15 — see WicMultiCentreDayTests). The move is the
    /// "Assign Agent" path, <see cref="GSDDashboard.API.Modules.WicShifts.WicShiftService.CreateAssignmentAsync"/>:
    /// an overlapping commitment at the previous centre is replaced in the same SaveChanges
    /// (toReplace / REPLACED_AUTOMATIC) and the new centre is upserted by location.
    /// </summary>
    private async Task<string?> SyncWicDutyFromShiftPlanAsync(
        ShiftEntry shift, string? locationHint, bool explicitTypeChange, bool wicDutyRequested = false)
    {
        var isHalfAl = string.Equals(shift.ShiftType, ShiftTypes.HalfAL, StringComparison.OrdinalIgnoreCase);
        var isWicDuty = string.Equals(shift.ShiftType, ShiftTypes.WicDuty, StringComparison.OrdinalIgnoreCase)
            || (isHalfAl && wicDutyRequested);
        // A pure task-badge change (no explicit type change) must not stand down WIC
        // rows: "WIC" as a task badge on a WORKING row is not WIC on-site duty.
        if (!isWicDuty && (!explicitTypeChange || shift.ShiftType == null)) return null;

        var rows = await _db.WicShiftEntries
            .Where(w => w.EmployeeId == shift.EmployeeId && w.ShiftDate == shift.ShiftDate)
            .ToListAsync();

        if (!isWicDuty)
        {
            foreach (var w in rows.Where(w => w.IsOnSite)) w.IsOnSite = false;
            return null;
        }

        WicLocation? location = null;
        if (!string.IsNullOrWhiteSpace(locationHint))
            location = await _db.WicLocations.FirstOrDefaultAsync(l => l.IsActive && l.LocationCode == locationHint);
        if (location == null && !string.IsNullOrWhiteSpace(shift.AgentTask) && !AgentTasks.IsNonLocationValue(shift.AgentTask))
            location = await _db.WicLocations.FirstOrDefaultAsync(l => l.IsActive &&
                (l.DisplayName == shift.AgentTask || l.LocationCode == shift.AgentTask));
        if (location == null)
        {
            var onSite = rows.FirstOrDefault(w => w.IsOnSite && !string.IsNullOrWhiteSpace(w.SupportLocation));
            if (onSite != null)
                location = await _db.WicLocations.FirstOrDefaultAsync(l => l.IsActive && l.DisplayName == onSite.SupportLocation);
        }
        if (location == null)
        {
            var emp = await _db.Employees.FirstOrDefaultAsync(e => e.EmployeeId == shift.EmployeeId);
            if (emp?.FullName != null)
            {
                // Same rule (and the same resolver) the roster generator's MAIN
                // auto-detection uses: pick the agent's MAIN centre that is OPEN on
                // THIS date, in assignment order — never simply the first MAIN row,
                // which put an agent in a centre that is shut that weekday. Several
                // open centres resolve to the first, exactly as the generator's
                // first-open choice did before the dual-centre rule.
                var mains = await _db.WicAgentAssignments
                    .Where(a => a.IsActive && a.AssignmentType == "MAIN" && a.EmployeeName == emp.FullName)
                    .OrderBy(a => a.Id)
                    .ToListAsync();
                if (mains.Count > 0)
                {
                    var allHours = await _db.WicOpeningHours.ToListAsync();
                    foreach (var m in mains)
                    {
                        var candidate = await _db.WicLocations.FirstOrDefaultAsync(l => l.IsActive &&
                            (l.LocationCode == m.LocationCode || l.LocationCodeLegacy == m.LocationCode));
                        if (candidate == null) continue;
                        if (WicHoursResolver.IsOpenOn(allHours, candidate, shift.ShiftDate))
                        {
                            location = candidate;
                            break;
                        }
                    }
                    // The agent HAS a main centre, but none of them is open today.
                    // Write no WIC row and say exactly why, instead of resurrecting
                    // the closed day or falling through to the generic message.
                    if (location == null) return "NO_OPEN_MAIN";
                }
            }
        }
        if (location == null)
            return "WIC duty was saved, but no WIC centre could be resolved for this day. " +
                   "Open WIC Attendance and use \"Assign Agent\" to set the centre.";

        var start = shift.ShiftStart;
        var end   = shift.ShiftEnd;
        var centreHours = await _db.WicOpeningHours.ToListAsync();
        var (dutyStart, dutyEnd) = WicWorkingShift.CentreWindow(centreHours, location, shift.ShiftDate);
        // A HALF_AL row's times are its WORKING part — never backfilled from the centre.
        if (!isHalfAl && (string.IsNullOrWhiteSpace(start) || string.IsNullOrWhiteSpace(end)))
        {
            if (string.IsNullOrWhiteSpace(start)) start = dutyStart ?? "08:00";
            if (string.IsNullOrWhiteSpace(end))   end   = dutyEnd   ?? "17:00";
            shift.ShiftStart = start;
            shift.ShiftEnd   = end;
        }

        // THE RULE (RTM 2026-10-14): the on-site WorkingShift is the agent's Shift Plan cell
        // cut to the centre's resolved window (WicWorkingShift). The cell's own times are
        // never replaced by the centre's hours except when the cell carried none above.
        // When the two do not touch, the CENTRE's window is written — never the cell's own
        // window (RTM 2026-10-15 item 4). For a HALF_AL day this is exactly the intersection
        // of the WORKING part and the centre's window (requirement 1).
        var workingShift = WicWorkingShift.Slice(shift.ShiftStart, shift.ShiftEnd, dutyStart, dutyEnd)
                           ?? WicWorkingShift.FallbackWindow(dutyStart, dutyEnd)
                           ?? $"{start}-{end}";

        // AgentTask carries the (truncated) centre name, the convention every WIC reader uses.
        // A HALF_AL row is NOT marked IsWicDuty: the startup cleanup zeroes that flag on any
        // non-WIC_DUTY row, and the WIC commitment lives on the WicShiftEntries row.
        shift.AgentTask = location.DisplayName.Length > 20 ? location.DisplayName[..20] : location.DisplayName;
        if (!isHalfAl) shift.IsWicDuty = true;

        var target = rows.FirstOrDefault(w =>
            string.Equals(w.SupportLocation, location.DisplayName, StringComparison.OrdinalIgnoreCase));
        if (target != null)
        {
            target.WorkingShift = workingShift;
            target.LocationCode = location.LocationCode;
            target.IsOnSite     = true;
            target.IsGSDDay     = false;
            target.IsOffDay     = false;
            target.Task         = "WIC";
        }
        else
        {
            _db.WicShiftEntries.Add(new WicShiftEntry
            {
                EmployeeId      = shift.EmployeeId,
                ShiftDate       = shift.ShiftDate,
                DayOfWeek       = shift.ShiftDate.DayOfWeek.ToString(),
                SupportLocation = location.DisplayName,
                LocationCode    = location.LocationCode,
                IsOnSite        = true,
                IsGSDDay        = false,
                IsOffDay        = false,
                WorkingShift    = workingShift,
                Task            = "WIC",
            });
        }

        // THE MULTI-CENTRE RULE (RTM 2026-10-15): a cell edit for ONE centre must never
        // narrow the day's ShiftEntries row so that the agent's OTHER centre falls out of
        // it. When this date holds 2+ on-site WIC rows the row is widened to their span
        // (earliest start .. latest end); a row that already covers the span is untouched,
        // so the edit still wins for everything inside it.
        var otherParts = rows
            .Where(w => w.IsOnSite && !ReferenceEquals(w, target))
            .Where(w => !string.Equals(w.SupportLocation, location.DisplayName, StringComparison.OrdinalIgnoreCase))
            .Select(w => w.WorkingShift)
            .Append(workingShift);
        if (WicWorkingShift.WidenDaily(shift.ShiftStart, shift.ShiftEnd, otherParts) is { } widened)
        {
            shift.ShiftStart = widened.Start;
            shift.ShiftEnd   = widened.End;
        }
        return null;
    }


    // Per-hour headcount for the Coverage-per-Hour chart on the Shift Plan page.
    // "Voice" only counts agents whose effective Task (see AgentTasks.Resolve) is "Voice" —
    // Dispatcher/SME/SSP/Backlog/WIC/VWIC agents do not take calls and are shown as their own
    // bucket instead, even though they may be on a WORKING shift at the same hour.
    public record CoverageSlot(string Hour, int Voice, int Vwic, int Wic, int Backlog, int Other, int Al, int Sick, int Training, int Off, bool BelowThreshold, int MinRequired);
    public record CoverageResponse(string Date, List<CoverageSlot> Slots, int Threshold);

    public async Task<CoverageResponse> GetCoverageAsync(DateOnly date)
    {
        // Per-hour minimum: <08:00 → 1,  08:00–17:00 → 3,  ≥17:00 → 1
        static int MinRequired(int h) => h < 8 ? 1 : h < 17 ? 3 : 1;

        // Holiday minimum override (config key, default = current behaviour). The
        // Voice/Backlog region is NRW: a national German holiday or an NRW regional
        // holiday makes the day a holiday for this coverage bar.
        int? holidayMin = int.TryParse(_config["Coverage:HolidayMin"], out var hm) ? hm : (int?)null;
        var dateHolidays = await _db.PublicHolidays.Where(h => h.HolidayDate == date).ToListAsync();
        bool isHoliday = dateHolidays.Any(h => HolidayMatcher.Applies(h, "DE", "NRW"));

        var shifts = await _db.ShiftEntries
            .Where(s => s.ShiftDate == date)
            .Join(_db.Employees, s => s.EmployeeId, e => e.EmployeeId, (s, e) => new { Shift = s, Employee = e })
            .Where(x => x.Employee.IsActive && x.Employee.PrimaryRole != "2nd Level")
            .ToListAsync();

        var slots = new List<CoverageSlot>();
        for (int h = 7; h <= 18; h++)
        {
            var hour = $"{h:D2}:00";
            var timeSpan = new TimeSpan(h, 0, 0);
            int voice = 0, vwic = 0, wic = 0, backlog = 0, other = 0, al = 0, sick = 0, training = 0, off = 0;

            foreach (var x in shifts)
            {
                var s = x.Shift;
                var st = s.ShiftType;
                if (st == ShiftTypes.AnnualLeave || st == ShiftTypes.HalfAL) { al++; continue; }
                if (st == ShiftTypes.SickLeave) { sick++; continue; }
                if (st == ShiftTypes.Training) { training++; continue; }
                if (st == ShiftTypes.Off || st == ShiftTypes.OffWeekend || st == ShiftTypes.PublicHol) { off++; continue; }
                if (st == ShiftTypes.Working || st == ShiftTypes.WicDuty)
                {
                    if (s.ShiftStart == null || s.ShiftEnd == null) continue;
                    if (!TimeSpan.TryParse(s.ShiftStart, out var start) || !TimeSpan.TryParse(s.ShiftEnd, out var end)) continue;
                    if (timeSpan < start || timeSpan >= end) continue;

                    if (st == ShiftTypes.WicDuty || s.IsWicDuty) { wic++; continue; }

                    // WORKING shift: bucket by the agent's effective Task, never assume Voice.
                    var task = AgentTasks.Resolve(s.AgentTask, x.Employee.PrimaryRole);
                    if (string.Equals(task, "Voice", StringComparison.OrdinalIgnoreCase)) voice++;
                    else if (string.Equals(task, "VWIC", StringComparison.OrdinalIgnoreCase)) vwic++;
                    else if (string.Equals(task, "WIC", StringComparison.OrdinalIgnoreCase)) wic++;
                    else if (string.Equals(task, "Backlog", StringComparison.OrdinalIgnoreCase)) backlog++;
                    else other++; // Dispatcher, SME, SSP, or no task/role match — not call-taking capacity
                }
            }
            int min = isHoliday && holidayMin.HasValue ? holidayMin.Value : MinRequired(h);
            // Threshold reflects real Voice availability only (see feedback: "44 Voice never happened").
            slots.Add(new CoverageSlot(hour, voice, vwic, wic, backlog, other, al, sick, training, off, voice < min, min));
        }
        return new CoverageResponse(date.ToString("yyyy-MM-dd"), slots, 3);
    }

    public async Task<byte[]> ExportToExcelAsync(ShiftFilterParams f)
    {
        var rows = await GetShiftsAsync(f);

        var from = f.From != null && DateOnly.TryParse(f.From, out var fd) ? fd : DateOnly.FromDateTime(DateTime.Today);
        var to   = f.To   != null && DateOnly.TryParse(f.To,   out var td) ? td : from;

        var dates = new List<DateOnly>();
        for (var d = from; d <= to; d = d.AddDays(1)) dates.Add(d);

        var agents = rows
            .GroupBy(r => r.EmployeeId)
            .Select(g => new {
                EmployeeId   = g.Key,
                FullName     = g.First().FullName,
                TeamLead     = g.First().TeamLeadName,
                Role         = g.First().PrimaryRole,
                ShiftsByDate = g.ToDictionary(r => r.ShiftDate)
            })
            .OrderBy(a => a.TeamLead)
            .ThenBy(a => a.FullName)
            .ToList();

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Shift Plan");

        // Fixed header columns
        var fixedCols = new[] { "Name", "Team Lead", "Role" };
        for (var c = 0; c < fixedCols.Length; c++)
        {
            var hCell = ws.Cell(1, c + 1);
            hCell.Value = fixedCols[c];
            hCell.Style.Font.Bold = true;
            hCell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e40af");
            hCell.Style.Font.FontColor = XLColor.White;
        }
        // Date header columns
        for (var i = 0; i < dates.Count; i++)
        {
            var hCell = ws.Cell(1, 4 + i);
            hCell.Value = dates[i].ToString("ddd dd.MM");
            hCell.Style.Font.Bold = true;
            hCell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e40af");
            hCell.Style.Font.FontColor = XLColor.White;
            hCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        // Data rows — one row per agent, one column per date
        for (var r = 0; r < agents.Count; r++)
        {
            var agent = agents[r];
            var er = r + 2;
            ws.Cell(er, 1).Value = agent.FullName ?? agent.EmployeeId;
            ws.Cell(er, 2).Value = agent.TeamLead ?? "";
            ws.Cell(er, 3).Value = agent.Role ?? "";

            for (var i = 0; i < dates.Count; i++)
            {
                var cell = ws.Cell(er, 4 + i);
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                if (!agent.ShiftsByDate.TryGetValue(dates[i], out var shift)) continue;

                var label = shift.ShiftType switch
                {
                    ShiftTypes.Working      => shift.ShiftStart != null && shift.ShiftEnd != null
                        ? $"WORK {shift.ShiftStart}-{shift.ShiftEnd}" : "WORK",
                    ShiftTypes.WicDuty      => shift.ShiftStart != null && shift.ShiftEnd != null
                        ? $"WIC {shift.ShiftStart}-{shift.ShiftEnd}" : "WIC",
                    ShiftTypes.AnnualLeave  => "AL",
                    ShiftTypes.HalfAL       => "HALF AL",
                    ShiftTypes.SickLeave    => "SL",
                    ShiftTypes.UnpaidLeave  => "UL",
                    ShiftTypes.Training     => "TRAINING",
                    ShiftTypes.Off          => "OFF",
                    ShiftTypes.OffWeekend   => "WE",
                    ShiftTypes.PublicHol    => "PH",
                    ShiftTypes.LocalPH      => "LPH",
                    ShiftTypes.CompDay      => "CD",
                    ShiftTypes.CompOff      => "CO",
                    ShiftTypes.Resigned     => "RESIGNED",
                    ShiftTypes.Empty        => "",
                    _                       => shift.ShiftType
                };
                cell.Value = label;

                switch (shift.ShiftType)
                {
                    case ShiftTypes.Working:
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#dcfce7"); break;
                    case ShiftTypes.WicDuty:
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#e0f0ff"); break;
                    case ShiftTypes.AnnualLeave:
                    case ShiftTypes.HalfAL:
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#fff3cd"); break;
                    case ShiftTypes.SickLeave:
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#ffe4e4"); break;
                    case ShiftTypes.Training:
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#ede9fe"); break;
                }
            }
        }

        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }
}

public static class ShiftEndpointMapper
{
    // Bulk RTM Entry has no date field: the entry day is the day it is entered, taken
    // from the server's local date (Europe/Berlin). A caller that omits the date gets
    // today; an explicit but unparsable date still fails closed below.
    private static AssignShiftDto WithTodayWhenMissing(AssignShiftDto dto) =>
        string.IsNullOrWhiteSpace(dto.ShiftDate)
            ? dto with { ShiftDate = DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd") }
            : dto;

    private static IResult? CheckManualAccess(HttpContext ctx)
    {
        if (ctx.User.Identity?.IsAuthenticated != true)
            return Results.Json(new { error = "Authentication required" }, statusCode: 401);
        var role = ctx.User.FindFirst(AuthClaims.Role)?.Value;
        var actor = ctx.User.FindFirst(AuthClaims.Kid)?.Value;
        if (role is AppRoles.Dev or AppRoles.Rtm or AppRoles.TeamLead &&
            !string.IsNullOrWhiteSpace(actor) && actor.Length <= 100)
            return null;
        ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("RBAC")
            .LogInformation("Manual shift edit forbidden: role={Role}", role);
        return Results.Json(new { error = "Forbidden" }, statusCode: 403);
    }

    public static void MapShiftEndpoints(this WebApplication app)
    {
        var grp = app.MapGroup("/api/shifts").WithTags("Shifts");

        grp.MapGet("/", async (string? from, string? to, string? teamLead, string? role, string? engagement, string? shiftType, ShiftService svc) =>
        {
            var f = new ShiftFilterParams(from, to, teamLead, role, engagement, shiftType);
            return Results.Ok(await svc.GetShiftsAsync(f));
        });

        grp.MapGet("/working-today", async (string? date, ShiftService svc) =>
        {
            var d = date != null && DateOnly.TryParse(date, out var pd) ? pd : DateOnly.FromDateTime(DateTime.Today);
            return Results.Ok(await svc.GetWorkingTodayAsync(d));
        });

        grp.MapPatch("/{id:int}", async (int id, ShiftUpdateDto dto, ShiftService svc, HttpContext ctx) =>
        {
            var denied = CheckManualAccess(ctx);
            if (denied != null) return denied;
            var result = await svc.UpdateShiftAsync(id, dto, ctx.User.FindFirst(AuthClaims.Kid)!.Value);
            if (result.Error == "not_found") return Results.NotFound();
            if (result.Error != null) return Results.BadRequest(new { error = result.Error });
            return result.Warning == null
                ? Results.Ok(result.Row)
                : Results.Ok(new { row = result.Row, wicWarning = result.Warning });
        });

        grp.MapPatch("/{id:int}/manual", async (int id, ShiftUpdateDto dto, ShiftService svc, HttpContext ctx) =>
        {
            var denied = CheckManualAccess(ctx);
            if (denied != null) return denied;
            var result = await svc.UpdateShiftAsync(id, dto, ctx.User.FindFirst(AuthClaims.Kid)!.Value);
            if (result.Error == "not_found") return Results.NotFound();
            if (result.Error != null) return Results.BadRequest(new { error = result.Error });
            return result.Warning == null
                ? Results.Ok(result.Row)
                : Results.Ok(new { row = result.Row, wicWarning = result.Warning });
        });

        grp.MapPost("/assign", async (AssignShiftDto dto, ShiftService svc, HttpContext ctx) =>
        {
            var denied = CheckManualAccess(ctx);
            if (denied != null) return denied;
            var result = await svc.AssignShiftAsync(dto, ctx.User.FindFirst(AuthClaims.Kid)!.Value, allowSameTypeEdit: false);
            if (result.DuplicateError != null) return Results.Conflict(new { error = result.DuplicateError });
            if (result.Row == null) return Results.BadRequest(new { error = "Invalid date, unknown employee, or date beyond the planning horizon" });
            return result.Warning == null
                ? Results.Ok(result.Row)
                : Results.Ok(new { row = result.Row, wicWarning = result.Warning });
        });

        grp.MapPost("/assign/bulk", async (AssignShiftDto dto, ShiftService svc, HttpContext ctx) =>
        {
            var denied = CheckManualAccess(ctx);
            if (denied != null) return denied;
            var result = await svc.AssignShiftAsync(WithTodayWhenMissing(dto));
            if (result.DuplicateError != null) return Results.Conflict(new { error = result.DuplicateError });
            if (result.Row == null) return Results.BadRequest(new { error = "Invalid date, unknown employee, or date beyond the planning horizon" });
            return result.Warning == null
                ? Results.Ok(result.Row)
                : Results.Ok(new { row = result.Row, wicWarning = result.Warning });
        });

        grp.MapPost("/assign/manual", async (AssignShiftDto dto, ShiftService svc, HttpContext ctx) =>
        {
            var denied = CheckManualAccess(ctx);
            if (denied != null) return denied;
            var result = await svc.AssignShiftAsync(WithTodayWhenMissing(dto), ctx.User.FindFirst(AuthClaims.Kid)!.Value);
            if (result.DuplicateError != null) return Results.Conflict(new { error = result.DuplicateError });
            if (result.Row == null) return Results.BadRequest(new { error = "Invalid date, unknown employee, or date beyond the planning horizon" });
            return result.Warning == null
                ? Results.Ok(result.Row)
                : Results.Ok(new { row = result.Row, wicWarning = result.Warning });
        });

        grp.MapGet("/coverage", async (string? date, ShiftService svc) =>
        {
            var d = date != null && DateOnly.TryParse(date, out var pd) ? pd : DateOnly.FromDateTime(DateTime.Today);
            return Results.Ok(await svc.GetCoverageAsync(d));
        });

        grp.MapPost("/validate", async (ShiftValidateRequest req, ShiftValidationService svc) =>
        {
            var result = await svc.ValidateAsync(req.ShiftId, req.ShiftType, req.ShiftStart, req.ShiftEnd);
            return Results.Ok(result);
        });

        grp.MapGet("/{id:int}/wic-entries", async (int id, GSDDashboard.API.Data.GSDContext db) =>
        {
            var shift = await db.ShiftEntries.FindAsync(id);
            if (shift == null) return Results.NotFound(new { error = "Shift not found" });
            var entries = await db.WicShiftEntries
                .Where(w => w.EmployeeId == shift.EmployeeId && w.ShiftDate == shift.ShiftDate && w.IsOnSite)
                .Select(w => new { supportLocation = w.SupportLocation, workingShift = w.WorkingShift })
                .ToListAsync();
            return Results.Ok(new { employeeId = shift.EmployeeId, date = shift.ShiftDate.ToString("yyyy-MM-dd"), entries });
        });

        grp.MapPost("/{id:int}/swap", async (int id, SwapShiftDto dto, GSDDashboard.API.Data.GSDContext db) =>
        {
            var original = await db.ShiftEntries.FindAsync(id);
            if (original == null) return Results.NotFound(new { error = "Shift not found" });
            if (db.PreserveManualShift(original, "Shift swap source"))
                return Results.Conflict(new { error = "Manual shift is protected; edit the cell directly." });
            if (string.IsNullOrWhiteSpace(dto.NewEmployeeId))
                return Results.BadRequest(new { error = "NewEmployeeId required" });

            var newEmp = await db.Employees.FirstOrDefaultAsync(e => e.EmployeeId == dto.NewEmployeeId);
            if (newEmp == null) return Results.NotFound(new { error = $"Employee '{dto.NewEmployeeId}' not found" });

            var date      = original.ShiftDate;
            var newShift = await db.ShiftEntries.FirstOrDefaultAsync(s => s.EmployeeId == dto.NewEmployeeId && s.ShiftDate == date);
            if (db.PreserveManualShift(newShift, "Shift swap target"))
                return Results.Conflict(new { error = "Replacement has a protected manual shift; edit the cell directly." });
            var shiftType = original.ShiftType ?? "WIC_DUTY";
            var start     = original.ShiftStart;
            var end       = original.ShiftEnd;
            var task      = original.AgentTask;
            var locId     = original.LocationId;
            var oldEmpId  = original.EmployeeId;

            // Load WicShiftEntries to transfer
            var wicEntries = await db.WicShiftEntries
                .Where(w => w.EmployeeId == oldEmpId && w.ShiftDate == date)
                .ToListAsync();

            // Guard: if the replacement already has a WicShiftEntry for any of the same
            // locations on the same date, the EmployeeId reassignment would violate
            // UQ_WicShift_EmpDateLoc — reject clearly rather than throw 500.
            if (wicEntries.Count > 0)
            {
                var oldLocations = wicEntries
                    .Where(w => w.SupportLocation != null)
                    .Select(w => w.SupportLocation!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var collisions = await db.WicShiftEntries
                    .Where(w => w.EmployeeId == dto.NewEmployeeId && w.ShiftDate == date
                                && w.SupportLocation != null && oldLocations.Contains(w.SupportLocation))
                    .Select(w => w.SupportLocation!)
                    .ToListAsync();

                if (collisions.Count > 0)
                    return Results.Conflict(new
                    {
                        error = $"Cannot swap: {newEmp.FullName ?? dto.NewEmployeeId} already has WIC assignments at the same location(s) on {date:dd.MM.yyyy}: {string.Join(", ", collisions)}. / Kann nicht getauscht werden: {newEmp.FullName ?? dto.NewEmployeeId} hat bereits WIC-Einsätze an denselben Standorten am {date:dd.MM.yyyy}: {string.Join(", ", collisions)}."
                    });
            }

            // Soft-delete the original: set to EMPTY
            original.ShiftType    = "EMPTY";
            original.IsWicDuty    = false;
            original.AgentTask    = null;
            original.LocationId   = null;

            // Transfer WicShiftEntries from old to new employee
            foreach (var w in wicEntries) w.EmployeeId = dto.NewEmployeeId;

            // Create or update ShiftEntry for the new employee on the same date
            if (newShift != null)
            {
                newShift.ShiftType    = shiftType;
                newShift.IsWicDuty    = shiftType == "WIC_DUTY";
                newShift.ShiftStart   = start;
                newShift.ShiftEnd     = end;
                newShift.AgentTask    = task;
                newShift.LocationId   = locId;
                newShift.SourceModule = "SWAP";
            }
            else
            {
                db.ShiftEntries.Add(new ShiftEntry
                {
                    EmployeeId   = dto.NewEmployeeId,
                    ShiftDate    = date,
                    ShiftType    = shiftType,
                    IsWicDuty    = shiftType == "WIC_DUTY",
                    ShiftStart   = start,
                    ShiftEnd     = end,
                    AgentTask    = task,
                    LocationId   = locId,
                    SourceSheet  = "ASSIGN",
                    SourceModule = "SWAP",
                });
            }

            await db.SaveChangesAsync();
            return Results.Ok(new
            {
                swapped    = true,
                date       = date.ToString("yyyy-MM-dd"),
                from       = oldEmpId,
                to         = dto.NewEmployeeId,
                toName     = newEmp.FullName ?? dto.NewEmployeeId,
                shiftType,
            });
        });

        grp.MapGet("/download", async (string? from, string? to, string? teamLead, string? role, string? engagement, string? shiftType, ShiftService svc, HttpContext ctx) =>
        {
            var f = new ShiftFilterParams(from, to, teamLead, role, engagement, shiftType);
            var bytes = await svc.ExportToExcelAsync(f);
            var filename = $"ShiftReport_{DateTime.Today:yyyy-MM-dd}.xlsx";
            ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{filename}\"";
            return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        });
    }
}
