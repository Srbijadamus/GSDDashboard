using System.Globalization;
using System.Text.Json;
using ClosedXML.Excel;
using GSDDashboard.API.Data;
using GSDDashboard.API.Data.Models;
using GSDDashboard.API.Modules.Auth;
using Microsoft.EntityFrameworkCore;

namespace GSDDashboard.API.Services;

// ── DTOs ───────────────────────────────────────────────────────────────────────

public record RtmPlanAgent(string EmployeeId, string Name, string? Start, string? End);

/// <summary>One location × one day of the FORECAST plan. Status is CLOSED, UNCOVERED or
/// COVERED. UNCOVERED means the centre is open but nobody is planned there; COVERED carries
/// the planned agents (a PARTIAL day is still COVERED here — the RTM sees the agents).</summary>
public record RtmPlanDay(string Date, string Status, List<RtmPlanAgent> Agents);

public record RtmLocationPlan(string LocationCode, string City, string DisplayName, string Country, List<RtmPlanDay> Days, string? FullAddress, string OpeningHours);

public record RtmPlanResponse(string StartDate, string EndDate, List<RtmLocationPlan> Locations);

public record RtmPresentAgent(string EmployeeId, string Name, string? CheckIn, string? CheckOut);

/// <summary>One location × one day of ACTUAL attendance. Status is CLOSED, NOT_PRESENT or
/// PRESENT. PRESENT lists who was actually on site (kiosk check-in at a WIC, home office
/// excluded); PlannedAbsent lists the planned agents who did NOT show up on site.</summary>
public record RtmAttendanceDay(string Date, string Status, List<RtmPresentAgent> Present, List<string> PlannedAbsent);

public record RtmLocationAttendance(string LocationCode, string City, string DisplayName, string Country,
    int OpenDays, int DaysWithPresence, List<RtmAttendanceDay> Days, string? FullAddress, string OpeningHours);

public record RtmAttendanceResponse(string StartDate, string EndDate, List<RtmLocationAttendance> Locations);

/// <summary>One name/time line of a daily-corrections cell. Time is the agent's HH:mm–HH:mm
/// window, or null for a "Closed"/"Uncovered" line or an agent without a time.</summary>
public record RtmCorrectionLine(string Name, string? Time);

/// <summary>One changed location. Before/Now are the canonical cell texts (the comparison
/// base); BeforeLines/NowLines split the same content into name + time so the screen, the
/// e-mail copy and the Excel export render names and times in separate columns.</summary>
public record RtmCorrectionRow(
    string Date, string LocationCode, string Location, string? FullAddress,
    string Before, string Now,
    List<RtmCorrectionLine> BeforeLines, List<RtmCorrectionLine> NowLines);

public record RtmSnapshotInfo(string ReportType, string? PeriodFrom, string? PeriodTo, string? CreatedAt, string? CreatedBy);

public record RtmWeeklyResponse(RtmPlanResponse Plan, RtmSnapshotInfo? LastWeeklySent);

public record RtmCorrectionsResponse(bool NoWeeklySent, RtmSnapshotInfo? LastSent, List<RtmCorrectionRow> Changes);

public record MarkSentRequest(string ReportType, string? PeriodFrom, string? PeriodTo);

public record RtmOccupancyAgent(string EmployeeId, string Name, string? Start, string? End);

/// <summary>One open, staffed WIC location on the occupancy day, with its assigned engineers
/// and the minimum headcount it needs. Closed and empty (uncovered) locations are not listed.</summary>
public record RtmOccupancyLocation(
    string LocationCode, string DisplayName, string City, string? FullAddress,
    List<RtmOccupancyAgent> Agents, int MinRequired);

/// <summary>The "Today's occupancy" report — the daily WIC occupancy e-mail content.</summary>
public record RtmOccupancyResponse(
    string Date, int OpenLocationCount, int EngineerCount,
    List<RtmOccupancyLocation> Locations, List<string> Uncovered, List<string> Notes);

// ── Service ────────────────────────────────────────────────────────────────────

/// <summary>
/// RTM Reports: 7-day WIC forecast, daily corrections since the last sent report, and the
/// actual on-site attendance of last week. Read-only against GSDDashboard + ShiftKioskDB
/// (the latter through the same KioskProxyService WIC Attendance already uses).
///
/// The FORECAST plan reuses <see cref="WicPresenceResolver"/> exactly like the 28-day
/// outlook (<see cref="ForecastService"/>) — it only re-FORMATS the resolved presence into
/// names + times; there is no new coverage logic and no drift from the existing surfaces.
/// </summary>
public class RtmReportService
{
    private readonly GSDContext _db;
    private readonly IKioskProxy _proxy;

    public RtmReportService(GSDContext db, IKioskProxy proxy)
    {
        _db = db;
        _proxy = proxy;
    }

    private static readonly HashSet<string> PresentStatuses = new(StringComparer.OrdinalIgnoreCase)
    { "ACTIVE", "DONE", "PAUSE" };

    // ── Plan (forecast) — same source as the 28-day outlook ────────────────────

    public async Task<RtmPlanResponse> GetPlanAsync(DateOnly from, DateOnly to)
        => await LoadPlanAsync(from, to);

    // ── Today's occupancy ──────────────────────────────────────────────────────

    /// <summary>
    /// One open WIC day for the "Today's occupancy" tab: the open-location count, the
    /// planned-engineer count and one row per assigned engineer (the daily RTM e-mail).
    /// Reuses <see cref="LoadPlanAsync"/> for the plan itself (no new coverage logic) and
    /// only adds the per-location minimum, the "Uncovered" set and the suggested notes.
    /// </summary>
    public async Task<RtmOccupancyResponse> GetOccupancyAsync(DateOnly date)
    {
        var plan = await LoadPlanAsync(date, date);

        var locations = await _db.WicLocations.Where(l => l.IsActive).ToListAsync();
        var locByCode = locations.ToDictionary(l => l.LocationCode, StringComparer.OrdinalIgnoreCase);
        var allHours = await _db.WicOpeningHours.ToListAsync();

        var today = DateOnly.FromDateTime(DateTime.Today);
        int dow = (int)date.DayOfWeek;

        var occ = new List<RtmOccupancyLocation>();
        var uncovered = new List<string>();

        foreach (var loc in plan.Locations)
        {
            var day = loc.Days.FirstOrDefault();
            if (day == null || day.Status == "CLOSED") continue;

            locByCode.TryGetValue(loc.LocationCode, out var locInfo);
            var hours = WicHoursResolver.Resolve(allHours, loc.LocationCode, locInfo?.LocationCodeLegacy, dow, date);
            int minReq = hours?.MinRequired ?? locInfo?.MinAgentsRequired ?? 1;

            if (day.Status == "UNCOVERED")
            {
                uncovered.Add(LocationLabel(loc.LocationCode, loc.FullAddress, loc.City, loc.DisplayName));
                continue;
            }

            occ.Add(new RtmOccupancyLocation(
                loc.LocationCode, loc.DisplayName, loc.City, loc.FullAddress,
                day.Agents.Select(a => new RtmOccupancyAgent(a.EmployeeId, a.Name, a.Start, a.End)).ToList(),
                minReq));
        }

        var ordered = occ.OrderBy(l => l.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        var uncoveredOrdered = uncovered.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        int openCount = ordered.Count + uncoveredOrdered.Count;
        int engineerCount = ordered.Sum(l => l.Agents.Count);

        var notes = new List<string>();

        // (a) Understaffing: open but fewer planned than the minimum.
        foreach (var l in ordered)
            if (l.Agents.Count < l.MinRequired)
                notes.Add($"Only {l.Agents.Count} person instead of {l.MinRequired} in {LocationLabel(l.LocationCode, l.FullAddress, l.City, l.DisplayName)}");

        // Presence: a location where NO planned agent has checked in that day (kiosk ON_SHIFT
        // or a manual check-in, regardless of location and work mode) is flagged ONCE — "nobody
        // checked in yet" for today, "nobody present" for past days. As soon as one planned
        // agent of the day has checked in (from anywhere), the location is fine. Future days
        // have no presence check.
        if (date <= today)
        {
            var kiosk = await GetKioskForDateAsync(date);
            var presentIds = new HashSet<string>(
                kiosk.Values
                    .Where(r => PresentStatuses.Contains(r.AttendanceStatus ?? ""))
                    .Select(r => r.EmployeeId),
                StringComparer.OrdinalIgnoreCase);

            var verb = date == today ? "nobody checked in yet" : "nobody present";
            foreach (var l in ordered)
                if (l.Agents.All(a => !presentIds.Contains(a.EmployeeId)))
                    notes.Add($"{LocationLabel(l.LocationCode, l.FullAddress, l.City, l.DisplayName)}: {verb}");
        }

        return new RtmOccupancyResponse(
            date.ToString("yyyy-MM-dd"), openCount, engineerCount, ordered, uncoveredOrdered, notes);
    }

    /// <summary>Loads and resolves the WIC plan for [from, to] through the same primitives
    /// ForecastService uses, then projects the contributing agents into name + time.</summary>
    private async Task<RtmPlanResponse> LoadPlanAsync(DateOnly from, DateOnly to)
    {
        var locations = await _db.WicLocations
            .Where(l => l.IsActive)
            .OrderBy(l => l.Country).ThenBy(l => l.City)
            .ToListAsync();

        var allHours       = await _db.WicOpeningHours.ToListAsync();
        var publicHolidays = await _db.PublicHolidays
            .Where(ph => ph.HolidayDate >= from && ph.HolidayDate <= to)
            .ToListAsync();
        var wicEntries = await _db.WicShiftEntries
            .Where(w => w.ShiftDate >= from && w.ShiftDate <= to)
            .Join(_db.Employees.Where(e => e.IsActive && !TestAccounts.ExcludedEmployeeIds.Contains(e.EmployeeId)),
                  w => w.EmployeeId, e => e.EmployeeId, (w, e) => w)
            .ToListAsync();
        var shiftEntries = await _db.ShiftEntries
            .Where(s => s.ShiftDate >= from && s.ShiftDate <= to)
            .ToListAsync();
        var shiftByEmpDate = shiftEntries
            .GroupBy(s => (s.EmployeeId, s.ShiftDate))
            .ToDictionary(g => g.Key, g => ShiftDuplicateResolver.BestShiftEntry(g));
        var sickLeaves = await _db.SickLeaves
            .Where(sl => sl.EmployeeId != null && sl.FirstDay <= to && sl.LastDay >= from)
            .ToListAsync();

        var wicDutyEntriesAll = WicPresenceResolver.CandidateDutyRows(shiftEntries)
            .Where(s => !TestAccounts.IsExcluded(s.EmployeeId)).ToList();

        var activeEmployees = await _db.Employees
            .Where(e => e.IsActive && !TestAccounts.ExcludedEmployeeIds.Contains(e.EmployeeId))
            .ToListAsync();
        var empById = activeEmployees
            .ToDictionary(e => e.EmployeeId, e => e, StringComparer.OrdinalIgnoreCase);
        var activeAssignments = await _db.WicAgentAssignments.Where(a => a.IsActive).ToListAsync();
        var boIndex = WicBackOfficePriority.BuildIndex(activeAssignments, locations, activeEmployees);

        var locPlans = new List<RtmLocationPlan>();
        foreach (var loc in locations)
        {
            var days = new List<RtmPlanDay>();
            for (var date = from; date <= to; date = date.AddDays(1))
            {
                int dow = (int)date.DayOfWeek;
                var hours = WicHoursResolver.Resolve(allHours, loc.LocationCode, loc.LocationCodeLegacy, dow, date);
                bool isHoliday = HolidayMatcher.IsHoliday(loc, date, publicHolidays);
                bool isClosed = hours == null || hours.IsClosed || isHoliday;

                if (isClosed)
                {
                    days.Add(new RtmPlanDay(date.ToString("yyyy-MM-dd"), "CLOSED", new List<RtmPlanAgent>()));
                    continue;
                }

                var presence = WicPresenceResolver.Resolve(
                    loc, date, wicEntries, shiftByEmpDate, wicDutyEntriesAll,
                    empId => sickLeaves.Any(sl => sl.EmployeeId == empId && sl.FirstDay <= date && sl.LastDay >= date),
                    boIndex, allHours);

                var contributors = presence.Agents.Where(a => a.Contribution > 0).ToList();
                if (contributors.Count == 0)
                {
                    days.Add(new RtmPlanDay(date.ToString("yyyy-MM-dd"), "UNCOVERED", new List<RtmPlanAgent>()));
                    continue;
                }

                var agents = contributors
                    .Select(a =>
                    {
                        var name = empById.TryGetValue(a.EmployeeId, out var emp)
                            ? (emp.FullName ?? $"{emp.FirstName} {emp.LastName}".Trim())
                            : a.EmployeeId;
                        var (start, end) = WorkingWindow(a.Shift, a.OnSiteRow);
                        return new RtmPlanAgent(a.EmployeeId, name, start, end);
                    })
                    .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                days.Add(new RtmPlanDay(date.ToString("yyyy-MM-dd"), "COVERED", agents));
            }
            locPlans.Add(new RtmLocationPlan(
                loc.LocationCode, loc.City ?? "", loc.DisplayName, loc.Country ?? "DE", days, loc.FullAddress,
                OpeningHoursText(allHours, loc.LocationCode, loc.LocationCodeLegacy, from, to)));
        }

        return new RtmPlanResponse(from.ToString("yyyy-MM-dd"), to.ToString("yyyy-MM-dd"), locPlans);
    }

    // ── Last week attendance (actual presence) ─────────────────────────────────

    public async Task<RtmAttendanceResponse> GetLastWeekAsync(DateOnly monday)
    {
        var friday = monday.AddDays(4);
        var plan = await LoadPlanAsync(monday, friday);

        // Active WicLocations keyed by the postal code embedded in LocationCode
        // ("DE~<PLZ>~<City>~<Street>"). The kiosk's wic_centers.location is the same
        // string, so the numeric PLZ is the stable join key. (WicLocations.PostalCode is
        // NOT populated in the live DB — hence the extraction from LocationCode.)
        var locations = await _db.WicLocations.Where(l => l.IsActive).ToListAsync();
        var byPostal = locations
            .Select(l => (Loc: l, Plz: string.IsNullOrWhiteSpace(l.PostalCode) ? PlzOf(l.LocationCode) : l.PostalCode.Trim()))
            .Where(x => x.Plz != null)
            .GroupBy(x => x.Plz!)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Loc).ToList());

        var kioskByDate = new Dictionary<DateOnly, Dictionary<string, KioskAgentRecord>>();
        for (var d = monday; d <= friday; d = d.AddDays(1))
            kioskByDate[d] = await GetKioskForDateAsync(d);

        // Planned agents per (location, date), plus a reverse lookup so an agent with no
        // day_wic_center_id falls back to the location(s) they were planned at.
        var plannedIds = new Dictionary<(string Loc, string Date), HashSet<string>>();
        var plannedNames = new Dictionary<(string Loc, string Date), Dictionary<string, string>>();
        var plannedLocsByAgent = new Dictionary<(string Date, string Emp), List<string>>();
        foreach (var loc in plan.Locations)
            foreach (var day in loc.Days)
            {
                if (day.Status == "CLOSED") continue;
                var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var a in day.Agents)
                {
                    ids.Add(a.EmployeeId);
                    names[a.EmployeeId] = a.Name;
                    var key = (day.Date, a.EmployeeId);
                    if (!plannedLocsByAgent.TryGetValue(key, out var list))
                        plannedLocsByAgent[key] = list = new List<string>();
                    list.Add(loc.LocationCode);
                }
                plannedIds[(loc.LocationCode, day.Date)] = ids;
                plannedNames[(loc.LocationCode, day.Date)] = names;
            }

        // Actual presence per (date, location). A HOME_OFFICE check-in is never presence;
        // otherwise the day is attributed to the centre the agent checked in at
        // (day_wic_center_id -> WicLocations) or, without a centre, to their planned centre.
        var present = new Dictionary<(string Date, string Loc), List<(string Emp, string Name, string? In, string? Out)>>();
        foreach (var (date, kiosk) in kioskByDate)
        {
            var dateStr = date.ToString("yyyy-MM-dd");
            foreach (var r in kiosk.Values)
            {
                if (!PresentStatuses.Contains(r.AttendanceStatus ?? "")) continue;
                if (string.Equals(r.DayWorkLocation?.Trim(), "HOME_OFFICE", StringComparison.OrdinalIgnoreCase))
                    continue;
                List<string> targets;
                var mapped = MapKioskCenterToLocation(r.DayWicCenterLocation, byPostal);
                if (mapped != null) targets = new List<string> { mapped };
                else if (plannedLocsByAgent.TryGetValue((dateStr, r.EmployeeId), out var list)) targets = list;
                else targets = new List<string>();

                foreach (var loc in targets)
                {
                    var key = (dateStr, loc);
                    if (!present.TryGetValue(key, out var list2))
                        present[key] = list2 = new List<(string, string, string?, string?)>();
                    list2.Add((r.EmployeeId, r.Name, ToHhMm(r.CheckInTime), ToHhMm(r.CheckOutTime)));
                }
            }
        }

        var locList = new List<RtmLocationAttendance>();
        foreach (var loc in plan.Locations)
        {
            var days = new List<RtmAttendanceDay>();
            var openDays = 0;
            var presenceDays = 0;

            foreach (var day in loc.Days)
            {
                if (day.Status == "CLOSED")
                {
                    days.Add(new RtmAttendanceDay(day.Date, "CLOSED",
                        new List<RtmPresentAgent>(), new List<string>()));
                    continue;
                }

                openDays++;
                var key = (day.Date, loc.LocationCode);
                present.TryGetValue(key, out var presList);
                var presList2 = presList ?? new List<(string, string, string?, string?)>();
                var presentDtos = presList2
                    .Select(p => new RtmPresentAgent(p.Emp, p.Name, p.In, p.Out))
                    .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var presentIds = presList2.Select(p => p.Emp).ToHashSet(StringComparer.OrdinalIgnoreCase);

                var plannedAbsent = new List<string>();
                if (plannedNames.TryGetValue(key, out var names))
                    foreach (var (emp, name) in names)
                        if (!presentIds.Contains(emp))
                            plannedAbsent.Add(name);
                plannedAbsent.Sort(StringComparer.OrdinalIgnoreCase);

                var status = presentDtos.Count == 0 ? "NOT_PRESENT" : "PRESENT";
                if (presentDtos.Count > 0) presenceDays++;
                days.Add(new RtmAttendanceDay(day.Date, status, presentDtos, plannedAbsent));
            }

            locList.Add(new RtmLocationAttendance(
                loc.LocationCode, loc.City, loc.DisplayName, loc.Country,
                openDays, presenceDays, days, loc.FullAddress, loc.OpeningHours));
        }

        return new RtmAttendanceResponse(monday.ToString("yyyy-MM-dd"), friday.ToString("yyyy-MM-dd"), locList);
    }

    /// <summary>
    /// Maps the kiosk's <c>wic_centers.location</c> string ("DE~&lt;PLZ&gt;~&lt;City&gt;~&lt;Street&gt;")
    /// to a <see cref="WicLocation.LocationCode"/> by the postal code embedded in both strings.
    /// Where two centres share a postal code (Demmin), the street disambiguates. Returns null
    /// when the centre cannot be resolved — the caller then falls back to the planned location.
    /// </summary>
    private static string? MapKioskCenterToLocation(string? kioskLocation,
        Dictionary<string, List<WicLocation>> byPostal)
    {
        if (string.IsNullOrWhiteSpace(kioskLocation)) return null;
        var plz = PlzOf(kioskLocation);
        var street = StreetOf(kioskLocation);
        if (plz == null || !byPostal.TryGetValue(plz, out var candidates) || candidates.Count == 0)
            return null;
        if (candidates.Count == 1) return candidates[0].LocationCode;
        if (street != null)
            foreach (var c in candidates)
            {
                var locStreet = StreetOf(c.LocationCode);
                if (locStreet != null &&
                    (locStreet.Contains(street, StringComparison.OrdinalIgnoreCase) ||
                     street.Contains(locStreet, StringComparison.OrdinalIgnoreCase)))
                    return c.LocationCode;
            }
        return null; // ambiguous → fall back to planned
    }

    private static string? PlzOf(string? locationCode)
    {
        if (string.IsNullOrWhiteSpace(locationCode)) return null;
        var parts = locationCode.Split('~');
        return parts.Length >= 2 ? parts[1].Trim() : null;
    }

    private static string? StreetOf(string? locationCode)
    {
        if (string.IsNullOrWhiteSpace(locationCode)) return null;
        var parts = locationCode.Split('~');
        return parts.Length >= 4 ? parts[3].Trim() : null;
    }

    // ── Daily corrections ──────────────────────────────────────────────────────

    public async Task<RtmCorrectionsResponse> GetCorrectionsAsync(DateOnly date)
    {
        // Comparison base = the LAST SENT WEEKLY FORECAST that covers the selected day.
        // Daily "sent" snapshots are never the base (see MarkSentAsync).
        var weekly = await _db.RtmReportSnapshots
            .Where(s => s.ReportType == "WEEKLY" && s.PeriodFrom <= date && s.PeriodTo >= date)
            .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id)
            .FirstOrDefaultAsync();

        if (weekly == null || string.IsNullOrWhiteSpace(weekly.PayloadJson))
            return new RtmCorrectionsResponse(true, null, new List<RtmCorrectionRow>());

        RtmPlanResponse? before = null;
        try { before = JsonSerializer.Deserialize<RtmPlanResponse>(weekly.PayloadJson); }
        catch { before = null; }
        if (before == null)
            return new RtmCorrectionsResponse(true, null, new List<RtmCorrectionRow>());

        var dateStr = date.ToString("yyyy-MM-dd");
        var beforeByLoc = before.Locations
            .Where(l => l.Days.Any(d => d.Date == dateStr))
            .ToDictionary(
                l => l.LocationCode,
                l => (l.City, Day: l.Days.First(d => d.Date == dateStr)),
                StringComparer.OrdinalIgnoreCase);

        var nowPlan = await LoadPlanAsync(date, date);

        // Minimum headcount for the day, resolved exactly like the forecast/overview
        // (WicOpeningHours.MinRequired overrides the location default).
        var locations = await _db.WicLocations.Where(l => l.IsActive).ToListAsync();
        var locByCode = locations.ToDictionary(l => l.LocationCode, StringComparer.OrdinalIgnoreCase);
        var allHours = await _db.WicOpeningHours.ToListAsync();
        int dow = (int)date.DayOfWeek;

        var changes = new List<RtmCorrectionRow>();
        foreach (var loc in nowPlan.Locations)
        {
            var day = loc.Days.FirstOrDefault(d => d.Date == dateStr);
            if (day == null) continue;
            if (!beforeByLoc.TryGetValue(loc.LocationCode, out var b)) continue;
            // The canonical cell text (names + times) decides whether anything changed at
            // all; a row is then kept only when a planned agent was replaced, the location
            // fell below its minimum, or it became Uncovered/Closed — a pure time edit or a
            // merely-added agent is not a correction.
            if (string.Equals(PlanCellText(b.Day), PlanCellText(day), StringComparison.Ordinal)) continue;

            locByCode.TryGetValue(loc.LocationCode, out var locInfo);
            var hours = WicHoursResolver.Resolve(allHours, loc.LocationCode, locInfo?.LocationCodeLegacy, dow, date);
            int minReq = hours?.MinRequired ?? locInfo?.MinAgentsRequired ?? 1;

            if (!IsMeaningfulCorrection(b.Day, day, minReq)) continue;
            changes.Add(new RtmCorrectionRow(
                dateStr, loc.LocationCode, loc.City, loc.FullAddress,
                PlanCellText(b.Day), PlanCellText(day),
                PlanCellLines(b.Day), PlanCellLines(day)));
        }

        changes = changes.OrderBy(c => c.Location, StringComparer.OrdinalIgnoreCase).ToList();

        // Last DAILY "sent" record for this day (informational only — never the comparison base).
        var lastDaily = await _db.RtmReportSnapshots
            .Where(s => s.ReportType == "DAILY" && s.PeriodFrom == date && s.PeriodTo == date)
            .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id)
            .FirstOrDefaultAsync();

        return new RtmCorrectionsResponse(false, lastDaily == null ? null : MapInfo(lastDaily), changes);
    }

    /// <summary>True only for a correction RTM should see: a planned agent was replaced by a
    /// new one, the location now has fewer than its minimum headcount, or it lost coverage
    /// (now Uncovered or Closed). A change of only the time window, or a merely-added agent
    /// while every planned agent is still there, is not reported.</summary>
    private static bool IsMeaningfulCorrection(RtmPlanDay before, RtmPlanDay now, int minReq)
    {
        // Lost coverage (Uncovered/Closed) always shows.
        if (now.Status is "UNCOVERED" or "CLOSED")
            return true;

        var nowIds = now.Agents.Select(a => a.EmployeeId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Replacement: a planned agent is gone and a new agent took their place.
        var beforeIds = before.Agents.Select(a => a.EmployeeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool plannedMissing = before.Agents.Any(a => !nowIds.Contains(a.EmployeeId));
        bool newAgent = now.Agents.Any(a => !beforeIds.Contains(a.EmployeeId));
        if (plannedMissing && newAgent)
            return true;

        // Under the minimum headcount.
        return now.Agents.Count < minReq;
    }

    // ── Snapshots (Mark as sent) ───────────────────────────────────────────────

    public async Task<RtmSnapshotInfo?> GetLastWeeklySentAsync()
    {
        var snap = await _db.RtmReportSnapshots
            .Where(s => s.ReportType == "WEEKLY")
            .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id)
            .FirstOrDefaultAsync();
        return snap == null ? null : MapInfo(snap);
    }

    public async Task<(RtmSnapshotInfo Info, string? Error)> MarkSentAsync(
        string reportType, DateOnly from, DateOnly to, string? actor)
    {
        if (reportType is not ("WEEKLY" or "DAILY"))
            return (null!, "Report type must be WEEKLY or DAILY.");
        if (to < from)
            return (null!, "PeriodTo must not be before PeriodFrom.");

        var snap = new RtmReportSnapshot
        {
            ReportType  = reportType,
            PeriodFrom  = from,
            PeriodTo    = to,
            CreatedAt   = DateTime.UtcNow,
            CreatedBy   = actor,
            PayloadJson = null,
        };

        // WEEKLY: snapshot the plan it DISPLAYED — this is the comparison base for daily
        // corrections. DAILY: a lightweight "sent" record (date + KID) only; it must NOT
        // become the comparison base, so no plan payload is stored.
        if (reportType == "WEEKLY")
        {
            var plan = await LoadPlanAsync(from, to);
            snap.PayloadJson = JsonSerializer.Serialize(plan);
        }

        _db.RtmReportSnapshots.Add(snap);
        await _db.SaveChangesAsync();
        return (MapInfo(snap), null);
    }

    // ── Canonical cell text (display + diff + Excel) ───────────────────────────

    public static string PlanCellText(RtmPlanDay day)
    {
        if (day.Status == "CLOSED") return "Closed";
        if (day.Status == "UNCOVERED") return "Uncovered";
        return string.Join("\n", day.Agents.Select(a =>
            a.Start != null && a.End != null ? $"{a.Name} {a.Start}–{a.End}" : a.Name));
    }

    /// <summary>Splits a plan day into name/time lines for the daily-corrections columns.
    /// "Closed"/"Uncovered" become a single name-only line (empty time); a COVERED day yields
    /// one line per agent with the agent's HH:mm–HH:mm window (empty when there is no time).</summary>
    private static List<RtmCorrectionLine> PlanCellLines(RtmPlanDay day)
    {
        if (day.Status == "CLOSED") return new List<RtmCorrectionLine> { new("Closed", null) };
        if (day.Status == "UNCOVERED") return new List<RtmCorrectionLine> { new("Uncovered", null) };
        return day.Agents
            .Select(a => new RtmCorrectionLine(
                a.Name,
                a.Start != null && a.End != null ? $"{a.Start}–{a.End}" : null))
            .ToList();
    }

    public static string AttendanceCellText(RtmAttendanceDay day)
    {
        if (day.Status == "CLOSED") return "Closed";
        if (day.Status == "NOT_PRESENT") return "Not present";
        var lines = new List<string>();
        foreach (var p in day.Present)
        {
            var time = p.CheckIn != null ? (p.CheckOut != null ? $"{p.CheckIn}–{p.CheckOut}" : p.CheckIn) : null;
            lines.Add(time != null ? $"{p.Name} {time}" : p.Name);
        }
        foreach (var n in day.PlannedAbsent) lines.Add($"Planned: {n}");
        return string.Join("\n", lines);
    }

    // ── Excel exports ──────────────────────────────────────────────────────────

    public const int WeeklyDays = 14;

    private static readonly XLColor HeaderBlue     = XLColor.FromHtml("#1F4E79");
    private static readonly XLColor ClosedBg       = XLColor.FromHtml("#E7E6E6");
    private static readonly XLColor UncoveredBg    = XLColor.FromHtml("#F8CBAD");
    private static readonly XLColor AltRowBg       = XLColor.FromHtml("#DDEBF7");
    private static readonly XLColor CorrectionBg   = XLColor.FromHtml("#FFF2CC");
    private static readonly XLColor BorderGray     = XLColor.FromHtml("#BFBFBF");
    private static readonly XLColor ClosedFont     = XLColor.FromHtml("#595959");
    private static readonly XLColor UncoveredFont  = XLColor.FromHtml("#C00000");

    public async Task<byte[]> ExportWeeklyToExcelAsync(DateOnly start, string? actor)
    {
        var to = start.AddDays(WeeklyDays - 1);
        var plan = await LoadPlanAsync(start, to);
        var colDefs = DayColumns(start, VisibleDates(plan.Locations, start, to));

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("WIC Weekly Forecast");
        int lastCol = 2 + colDefs.Count;
        ApplyTitle(ws, "WIC Weekly Forecast", start, to, actor, lastCol);

        const int headerRow = 3;
        ws.Cell(headerRow, 1).Value = "Location";
        ws.Cell(headerRow, 2).Value = "Opening hours";
        for (var i = 0; i < colDefs.Count; i++)
            if (colDefs[i] is DateOnly d) ws.Cell(headerRow, i + 3).Value = DayHeader(d);
        StyleHeaderRow(ws, headerRow, lastCol);

        var r = headerRow + 1;
        var parity = 0;
        foreach (var loc in plan.Locations)
        {
            var locCell = ws.Cell(r, 1);
            locCell.Value = LocationLabel(loc.LocationCode, loc.FullAddress, loc.City, loc.DisplayName);
            locCell.Style.Font.Bold = true;
            locCell.Style.Alignment.WrapText = true;
            locCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;

            var ohCell = ws.Cell(r, 2);
            ohCell.Value = loc.OpeningHours;
            ohCell.Style.Alignment.WrapText = true;
            ohCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;

            var maxLines = VisualLines(LocationLabel(loc.LocationCode, loc.FullAddress, loc.City, loc.DisplayName), 32);
            maxLines = Math.Max(maxLines, VisualLines(loc.OpeningHours, 22));
            for (var i = 0; i < colDefs.Count; i++)
            {
                var cell = ws.Cell(r, i + 3);
                if (colDefs[i] is not DateOnly d)
                {
                    cell.Style.Fill.BackgroundColor = BorderGray;
                    continue;
                }
                var day = loc.Days.FirstOrDefault(x => x.Date == d.ToString("yyyy-MM-dd"))
                          ?? new RtmPlanDay(d.ToString("yyyy-MM-dd"), "CLOSED", new List<RtmPlanAgent>());
                SetPlanCell(cell, day, parity);
                maxLines = Math.Max(maxLines, VisualLines(PlanCellText(day), 22));
            }
            ws.Row(r).Height = Math.Max(22, maxLines * 14 + 4);
            r++;
            parity++;
        }

        ws.Column(1).Width = 34;
        ws.Column(2).Width = 22;
        for (var i = 0; i < colDefs.Count; i++)
            ws.Column(i + 3).Width = colDefs[i] is DateOnly ? 24 : 2;

        ThinBorders(ws, headerRow, r - 1, lastCol);
        ApplyTableSetup(ws, headerRow, lastCol, r - 1, freezeColumns: 2);

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public async Task<byte[]> ExportLastWeekToExcelAsync(DateOnly monday, string? actor)
    {
        var att = await GetLastWeekAsync(monday);
        var friday = monday.AddDays(4);

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("WIC Last Week Attendance");
        const int lastCol = 9;
        ApplyTitle(ws, "WIC Last Week Attendance", monday, friday, actor, lastCol);

        const int headerRow = 3;
        ws.Cell(headerRow, 1).Value = "Location";
        ws.Cell(headerRow, 2).Value = "Opening hours";
        for (var i = 0; i < 5; i++)
            ws.Cell(headerRow, i + 3).Value = DayHeader(monday.AddDays(i));
        ws.Cell(headerRow, 8).Value = "Open days";
        ws.Cell(headerRow, 9).Value = "Days with presence";
        StyleHeaderRow(ws, headerRow, lastCol);

        var r = headerRow + 1;
        var parity = 0;
        foreach (var loc in att.Locations)
        {
            var locCell = ws.Cell(r, 1);
            locCell.Value = LocationLabel(loc.LocationCode, loc.FullAddress, loc.City, loc.DisplayName);
            locCell.Style.Font.Bold = true;
            locCell.Style.Alignment.WrapText = true;
            locCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;

            var ohCell = ws.Cell(r, 2);
            ohCell.Value = loc.OpeningHours;
            ohCell.Style.Alignment.WrapText = true;
            ohCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;

            var maxLines = VisualLines(LocationLabel(loc.LocationCode, loc.FullAddress, loc.City, loc.DisplayName), 32);
            maxLines = Math.Max(maxLines, VisualLines(loc.OpeningHours, 22));
            for (var i = 0; i < loc.Days.Count && i < 5; i++)
            {
                var cell = ws.Cell(r, i + 3);
                SetAttendanceCell(cell, loc.Days[i], parity);
                maxLines = Math.Max(maxLines, VisualLines(AttendanceCellText(loc.Days[i]), 22));
            }
            ws.Cell(r, 8).Value = loc.OpenDays;
            ws.Cell(r, 9).Value = loc.DaysWithPresence;
            ws.Cell(r, 8).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Cell(r, 9).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Row(r).Height = Math.Max(22, maxLines * 14 + 4);
            r++;
            parity++;
        }

        ws.Column(1).Width = 34;
        ws.Column(2).Width = 22;
        for (var i = 3; i <= 7; i++) ws.Column(i).Width = 24;
        ws.Column(8).Width = 10;
        ws.Column(9).Width = 16;

        ThinBorders(ws, headerRow, r - 1, lastCol);
        ApplyTableSetup(ws, headerRow, lastCol, r - 1, freezeColumns: 2);

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public async Task<byte[]> ExportCorrectionsToExcelAsync(RtmCorrectionsResponse corr, string? actor, DateOnly date)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("WIC Daily Corrections");
        const int lastCol = 6;
        ApplyTitle(ws, $"WIC Daily Corrections – {date.ToString("ddd dd.MM.yyyy", CultureInfo.InvariantCulture)}", date, date, actor, lastCol);

        const int headerRow = 3;
        var headers = new[] { "Date", "Location", "Planned", "Opening hours", "Actual", "Opening hours" };
        for (var i = 0; i < headers.Length; i++)
            ws.Cell(headerRow, i + 1).Value = headers[i];
        StyleHeaderRow(ws, headerRow, lastCol);

        var r = headerRow + 1;
        foreach (var c in corr.Changes)
        {
            var dateCell = ws.Cell(r, 1);
            dateCell.Value = c.Date;
            dateCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

            var locCell = ws.Cell(r, 2);
            locCell.Value = LocationLabel(c.LocationCode, c.FullAddress, c.Location, c.Location);
            locCell.Style.Font.Bold = true;

            var beforeName = ws.Cell(r, 3);
            beforeName.Value = NamesText(c.BeforeLines);
            StyleCorrectionTextCell(beforeName);

            var beforeTime = ws.Cell(r, 4);
            beforeTime.Value = TimesText(c.BeforeLines);
            StyleCorrectionTextCell(beforeTime);

            var nowName = ws.Cell(r, 5);
            nowName.Value = NamesText(c.NowLines);
            StyleCorrectionTextCell(nowName);
            nowName.Style.Fill.BackgroundColor = CorrectionBg;

            var nowTime = ws.Cell(r, 6);
            nowTime.Value = TimesText(c.NowLines);
            StyleCorrectionTextCell(nowTime);
            nowTime.Style.Fill.BackgroundColor = CorrectionBg;

            var lines = Math.Max(NamesText(c.BeforeLines).Split('\n').Length, NamesText(c.NowLines).Split('\n').Length);
            ws.Row(r).Height = Math.Max(22, lines * 14 + 4);
            r++;
        }

        ws.Column(1).Width = 12;
        ws.Column(2).Width = 34;
        ws.Column(3).Width = 22;
        ws.Column(4).Width = 14;
        ws.Column(5).Width = 22;
        ws.Column(6).Width = 14;

        ThinBorders(ws, headerRow, Math.Max(r - 1, headerRow), lastCol);
        ApplyTableSetup(ws, headerRow, lastCol, Math.Max(r - 1, headerRow));

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static string NamesText(List<RtmCorrectionLine> lines) =>
        string.Join("\n", lines.Select(l => l.Name));

    private static string TimesText(List<RtmCorrectionLine> lines) =>
        string.Join("\n", lines.Select(l => l.Time ?? ""));

    private static void StyleCorrectionTextCell(IXLCell cell)
    {
        cell.Style.Alignment.WrapText = true;
        cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
    }

    public async Task<byte[]> ExportOccupancyToExcelAsync(RtmOccupancyResponse occ, DateOnly date, string? actor)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("WIC Occupancy");
        const int lastCol = 2;
        ApplyTitle(ws, "WIC Occupancy Overview", date, date, actor, lastCol);

        var summary = ws.Cell(3, 1);
        summary.Value = $"Open locations: {occ.OpenLocationCount} | Planned engineers: {occ.EngineerCount}";
        summary.Style.Font.Bold = true;
        ws.Range(3, 1, 3, 2).Merge();

        const int headerRow = 5;
        ws.Cell(headerRow, 1).Value = "Location";
        ws.Cell(headerRow, 2).Value = "Assigned Engineer";
        StyleHeaderRow(ws, headerRow, lastCol);

        var r = headerRow + 1;
        var parity = 0;
        foreach (var loc in occ.Locations)
        {
            foreach (var a in loc.Agents)
            {
                var lc = ws.Cell(r, 1);
                lc.Value = LocationLabel(loc.LocationCode, loc.FullAddress, loc.City, loc.DisplayName);
                ws.Cell(r, 2).Value = a.Name;
                if (parity % 2 == 1)
                {
                    lc.Style.Fill.BackgroundColor = AltRowBg;
                    ws.Cell(r, 2).Style.Fill.BackgroundColor = AltRowBg;
                }
                r++;
            }
            parity++;
        }
        int lastDataRow = r - 1;

        r++; // blank row
        var cov = ws.Cell(r, 1);
        cov.Value = occ.Uncovered.Count == 0 ? "All WICs are covered today." : $"Uncovered: {string.Join(", ", occ.Uncovered)}";
        cov.Style.Font.Bold = true;
        cov.Style.Font.FontColor = occ.Uncovered.Count == 0 ? XLColor.FromHtml("#2E7D32") : XLColor.FromHtml("#C00000");
        ws.Range(r, 1, r, 2).Merge();
        r += 2;

        ws.Cell(r, 1).Value = "Following to be considered:";
        ws.Cell(r, 1).Style.Font.Bold = true;
        r++;
        foreach (var n in occ.Notes)
        {
            ws.Cell(r, 1).Value = n;
            ws.Range(r, 1, r, 2).Merge();
            r++;
        }

        ws.Column(1).Width = 34;
        ws.Column(2).Width = 34;
        ThinBorders(ws, headerRow, Math.Max(lastDataRow, headerRow), lastCol);
        ApplyTableSetup(ws, headerRow, lastCol, Math.Max(lastDataRow, headerRow));

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    // ── Private helpers ────────────────────────────────────────────────────────

    private static (string? Start, string? End) WorkingWindow(ShiftEntry? sh, WicShiftEntry? onSite)
    {
        var (wsStart, wsEnd) = SplitWorkingShift(onSite?.WorkingShift);
        return (wsStart ?? sh?.ShiftStart, wsEnd ?? sh?.ShiftEnd);
    }

    private static (string? Start, string? End) SplitWorkingShift(string? workingShift)
    {
        if (string.IsNullOrWhiteSpace(workingShift)) return (null, null);
        var times = System.Text.RegularExpressions.Regex.Matches(workingShift, @"\d{1,2}:\d{2}");
        return times.Count >= 2 ? (times[0].Value, times[^1].Value) : (null, null);
    }

    private static string DayHeader(DateOnly d) =>
        d.ToString("ddd dd.MM.", CultureInfo.InvariantCulture);

    private static void ApplyTitle(IXLWorksheet ws, string title, DateOnly from, DateOnly to, string? actor, int lastCol)
    {
        var t = ws.Cell(1, 1);
        t.Value = title;
        t.Style.Font.Bold = true;
        t.Style.Font.FontSize = 14;
        if (lastCol > 1) ws.Range(1, 1, 1, lastCol).Merge();

        var p = ws.Cell(2, 1);
        p.Value = from == to ? $"{from:dd.MM.yyyy}" : $"{from:dd.MM.yyyy} – {to:dd.MM.yyyy}";
        p.Style.Font.Bold = true;

        var g = ws.Cell(2, 2);
        g.Value = $"Generated: {DateTime.Now:dd.MM.yyyy HH:mm} by {actor ?? "—"}";
        g.Style.Font.FontColor = ClosedFont;
        g.Style.Font.FontSize = 10;
        if (lastCol > 2)
        {
            ws.Range(2, 2, 2, lastCol).Merge();
            ws.Range(2, 2, 2, lastCol).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        }
    }

    private static void StyleHeaderRow(IXLWorksheet ws, int row, int lastCol)
    {
        for (var i = 1; i <= lastCol; i++)
        {
            var c = ws.Cell(row, i);
            c.Style.Font.Bold = true;
            c.Style.Font.FontColor = XLColor.White;
            c.Style.Fill.BackgroundColor = HeaderBlue;
            c.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            c.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            c.Style.Alignment.WrapText = true;
        }
        ws.Row(row).Height = 22;
    }

    private static void SetPlanCell(IXLCell cell, RtmPlanDay day, int parity)
    {
        cell.Style.Alignment.WrapText = true;
        cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
        cell.Value = PlanCellText(day);
        switch (day.Status)
        {
            case "CLOSED":
                cell.Style.Fill.BackgroundColor = ClosedBg;
                cell.Style.Font.FontColor = ClosedFont;
                break;
            case "UNCOVERED":
                cell.Style.Fill.BackgroundColor = UncoveredBg;
                cell.Style.Font.FontColor = UncoveredFont;
                cell.Style.Font.Bold = true;
                break;
            default:
                cell.Style.Fill.BackgroundColor = parity % 2 == 0 ? XLColor.White : AltRowBg;
                break;
        }
    }

    private static void SetAttendanceCell(IXLCell cell, RtmAttendanceDay day, int parity)
    {
        cell.Style.Alignment.WrapText = true;
        cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
        if (day.Status == "CLOSED")
        {
            cell.Value = "Closed";
            cell.Style.Fill.BackgroundColor = ClosedBg;
            cell.Style.Font.FontColor = ClosedFont;
            return;
        }
        if (day.Status == "NOT_PRESENT")
        {
            cell.Value = "Not present";
            cell.Style.Fill.BackgroundColor = UncoveredBg;
            cell.Style.Font.FontColor = UncoveredFont;
            cell.Style.Font.Bold = true;
            return;
        }
        cell.Style.Fill.BackgroundColor = parity % 2 == 0 ? XLColor.White : AltRowBg;
        var rt = cell.CreateRichText();
        var first = true;
        foreach (var p in day.Present)
        {
            if (!first) rt.AddNewLine();
            var time = p.CheckIn != null ? (p.CheckOut != null ? $"{p.CheckIn}–{p.CheckOut}" : p.CheckIn) : null;
            rt.AddText(time != null ? $"{p.Name} {time}" : p.Name);
            first = false;
        }
        foreach (var n in day.PlannedAbsent)
        {
            if (!first) rt.AddNewLine();
            rt.AddText($"Planned: {n}").SetItalic().SetFontColor(ClosedFont);
            first = false;
        }
    }

    private static void ThinBorders(IXLWorksheet ws, int firstRow, int lastRow, int lastCol)
    {
        if (lastRow < firstRow) return;
        var range = ws.Range(firstRow, 1, lastRow, lastCol);
        range.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        range.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        range.Style.Border.InsideBorderColor = BorderGray;
        range.Style.Border.OutsideBorderColor = BorderGray;
    }

    private static void ApplyTableSetup(IXLWorksheet ws, int headerRow, int lastCol, int lastRow, int freezeColumns = 1)
    {
        ws.SheetView.Freeze(headerRow, freezeColumns);
        ws.Range(headerRow, 1, headerRow, lastCol).SetAutoFilter();
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
        ws.PageSetup.FitToPages(1, 0);
        ws.PageSetup.SetRowsToRepeatAtTop(1, headerRow);
    }

    private static int VisualLines(string? text, int charsPerLine)
    {
        if (string.IsNullOrEmpty(text)) return 1;
        var lines = 0;
        foreach (var line in text.Split('\n'))
            lines += Math.Max(1, (int)Math.Ceiling(line.Length / (double)Math.Max(1, charsPerLine)));
        return Math.Max(1, lines);
    }

    private static string LocationLabel(string locationCode, string? fullAddress, string? city, string displayName)
    {
        var street = string.IsNullOrWhiteSpace(fullAddress) ? StreetOf(locationCode) : fullAddress.Trim();
        var c = string.IsNullOrWhiteSpace(city) ? displayName : city;
        return string.IsNullOrWhiteSpace(street) ? c : $"{c} – {street}";
    }

    private static readonly string[] DowNames = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };

    /// <summary>
    /// Summarised REGULAR (recurring, non-exception, non-holiday) opening hours of a location over
    /// [from, to], one line per day-range — e.g. "Mon–Thu 08:00–16:00" on one line and
    /// "Fri 08:00–14:00" on the next. Exceptions and holidays are deliberately omitted (the day
    /// cells already show "Closed" for those). Where the hours change mid-period (a newer
    /// EffectiveFrom), the newer range is appended with " from DD.MM.". Empty when the centre has
    /// no regular opening hours in the period.
    /// </summary>
    public static string OpeningHoursText(
        IEnumerable<WicOpeningHour> all, string locationCode, string? locationCodeLegacy, DateOnly from, DateOnly to)
    {
        var rows = all
            .Where(h => h.ExceptionDate == null &&
                        (h.LocationCode == locationCode ||
                         (locationCodeLegacy != null && h.LocationCode == locationCodeLegacy)))
            .ToList();

        if (rows.Count == 0) return "";

        // Per weekday: the sequence of (effectiveFrom, hours) windows active during the period.
        // Consecutive weekdays sharing the exact same sequence form one day-range.
        var byDow = new Dictionary<int, List<(DateOnly From, string? Hours)>>();
        for (var dow = 0; dow <= 6; dow++)
        {
            var dowRows = rows.Where(h => h.DayOfWeek == dow)
                              .OrderBy(h => h.EffectiveFrom ?? DateOnly.MinValue)
                              .ToList();
            if (dowRows.Count == 0) continue;

            var segs = new List<(DateOnly From, string? Hours)>();
            for (var i = 0; i < dowRows.Count; i++)
            {
                var effFrom = dowRows[i].EffectiveFrom ?? DateOnly.MinValue;
                var nextFrom = i + 1 < dowRows.Count
                    ? dowRows[i + 1].EffectiveFrom ?? DateOnly.MinValue
                    : DateOnly.MaxValue;
                var segStart = effFrom > from ? effFrom : from;
                var segEndExcl = nextFrom < to.AddDays(1) ? nextFrom : to.AddDays(1);
                if (segStart >= segEndExcl) continue;
                segs.Add((segStart, HoursText(dowRows[i])));
            }
            byDow[dow] = segs;
        }

        var lines = new List<string>();
        var d = 0;
        while (d <= 6)
        {
            if (!byDow.TryGetValue(d, out var segs) || segs.Count == 0) { d++; continue; }

            var end = d;
            while (end + 1 <= 6 && byDow.TryGetValue(end + 1, out var next) && SegmentsEqual(segs, next))
                end++;

            var dayLabel = DowNames[d] == DowNames[end] ? DowNames[d] : $"{DowNames[d]}–{DowNames[end]}";
            foreach (var (segFrom, hours) in segs)
            {
                if (string.IsNullOrEmpty(hours)) continue;
                var line = $"{dayLabel} {hours}";
                if (segFrom > from) line += $" from {segFrom:dd.MM.}";
                lines.Add(line);
            }

            d = end + 1;
        }

        return string.Join("\n", lines);
    }

    private static bool SegmentsEqual(
        List<(DateOnly From, string? Hours)> a, List<(DateOnly From, string? Hours)> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i].From != b[i].From || a[i].Hours != b[i].Hours) return false;
        return true;
    }

    private static string? HoursText(WicOpeningHour h)
    {
        if (h.IsClosed) return null;
        if (string.IsNullOrWhiteSpace(h.OpenTime) || string.IsNullOrWhiteSpace(h.CloseTime)) return null;
        var s = $"{h.OpenTime}–{h.CloseTime}";
        if (!string.IsNullOrWhiteSpace(h.OpenTime2) && !string.IsNullOrWhiteSpace(h.CloseTime2))
            s += $" / {h.OpenTime2}–{h.CloseTime2}";
        return s;
    }

    private static List<DateOnly> VisibleDates(List<RtmLocationPlan> locations, DateOnly from, DateOnly to)
    {
        var result = new List<DateOnly>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) { result.Add(d); continue; }
            var ds = d.ToString("yyyy-MM-dd");
            if (locations.Any(loc => loc.Days.Any(x => x.Date == ds && x.Status != "CLOSED")))
                result.Add(d);
        }
        return result;
    }

    // Column descriptors for the weekly forecast: null = the week-1/week-2 separator band.
    private static List<DateOnly?> DayColumns(DateOnly start, List<DateOnly> visible)
    {
        var result = new List<DateOnly?>();
        var week2 = start.AddDays(7);
        var inserted = false;
        foreach (var d in visible)
        {
            if (!inserted && d >= week2) { result.Add(null); inserted = true; }
            result.Add(d);
        }
        return result;
    }

    public static DateOnly NextMonday()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var days = ((int)DayOfWeek.Monday - (int)today.DayOfWeek + 7) % 7;
        if (days == 0) days = 7;
        return today.AddDays(days);
    }

    private static string? ToHhMm(string? dt)
    {
        // Kiosk timestamps are "YYYY-MM-DD HH:MM:SS[.ffffff]" (str() of a pyodbc datetime);
        // "HH:MM" sits at [11,16). Handles the ISO 'T' separator too.
        if (string.IsNullOrWhiteSpace(dt) || dt.Length < 16) return null;
        var hhmm = dt.Substring(11, 5);
        return hhmm.All(c => char.IsDigit(c) || c == ':') ? hhmm : null;
    }

    private static string? GetStr(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private async Task<Dictionary<string, KioskAgentRecord>> GetKioskForDateAsync(DateOnly date)
    {
        var result = new Dictionary<string, KioskAgentRecord>(StringComparer.OrdinalIgnoreCase);
        var (status, body) = await _proxy.GetAttendanceAsync(date.ToString("yyyy-MM-dd"), null);
        if (status != 200) return result;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var empId = GetStr(el, "employee_id");
                if (string.IsNullOrWhiteSpace(empId)) continue;
                var rec = new KioskAgentRecord(
                    empId,
                    GetStr(el, "full_name") ?? empId,
                    GetStr(el, "attendance_status"),
                    GetStr(el, "checkin_time"),
                    GetStr(el, "checkout_time"),
                    GetStr(el, "work_location"),
                    GetStr(el, "day_work_location"),
                    GetStr(el, "day_wic_center_location"));
                result[empId] = rec;
            }
        }
        catch { /* invalid feed → no kiosk data for this day */ }
        return result;
    }

    private static RtmSnapshotInfo MapInfo(RtmReportSnapshot s) =>
        new(s.ReportType,
            s.PeriodFrom.ToString("yyyy-MM-dd"),
            s.PeriodTo.ToString("yyyy-MM-dd"),
            s.CreatedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            s.CreatedBy);

    private sealed record KioskAgentRecord(
        string EmployeeId, string Name, string? AttendanceStatus,
        string? CheckInTime, string? CheckOutTime, string? WorkLocation,
        string? DayWorkLocation, string? DayWicCenterLocation);
}

// ── Endpoints (DEV and RTM only; 401 without a session, 403 otherwise) ────────

public static class RtmReportEndpointMapper
{
    public static void MapRtmReportEndpoints(this WebApplication app)
    {
        var grp = app.MapGroup("/api/rtm-reports").WithTags("RTM Reports");

        static IResult? Deny(HttpContext ctx)
        {
            if (ctx.User.Identity?.IsAuthenticated != true)
                return Results.Json(new { error = "Authentication required" },
                                    statusCode: StatusCodes.Status401Unauthorized);
            var role = ctx.User.FindFirst(AuthClaims.Role)?.Value;
            if (role is not (AppRoles.Dev or AppRoles.Rtm))
                return Results.Json(new { error = "Forbidden" },
                                    statusCode: StatusCodes.Status403Forbidden);
            return null;
        }

        static string ResolveActor(HttpContext ctx) =>
            ctx.User.FindFirst(AuthClaims.Kid)?.Value is { Length: > 0 and <= 100 } kid ? kid : "UI-MANUAL";

        grp.MapGet("/weekly", async (string? start, RtmReportService svc, HttpContext ctx) =>
        {
            if (Deny(ctx) is { } deny) return deny;
            var from = start != null && DateOnly.TryParse(start, out var d)
                ? d : RtmReportService.NextMonday();
            var plan = await svc.GetPlanAsync(from, from.AddDays(RtmReportService.WeeklyDays - 1));
            var last = await svc.GetLastWeeklySentAsync();
            return Results.Ok(new RtmWeeklyResponse(plan, last));
        });

        grp.MapGet("/last-week", async (string? monday, RtmReportService svc, HttpContext ctx) =>
        {
            if (Deny(ctx) is { } deny) return deny;
            DateOnly from;
            if (monday != null && DateOnly.TryParse(monday, out var d))
                from = d;
            else
            {
                var today = DateOnly.FromDateTime(DateTime.Today);
                var diff = ((int)today.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
                from = today.AddDays(-diff).AddDays(-7); // last week's Monday
            }
            return Results.Ok(await svc.GetLastWeekAsync(from));
        });

        grp.MapGet("/corrections", async (string? date, RtmReportService svc, HttpContext ctx) =>
        {
            if (Deny(ctx) is { } deny) return deny;
            var d = date != null && DateOnly.TryParse(date, out var parsed)
                ? parsed : DateOnly.FromDateTime(DateTime.Today);
            return Results.Ok(await svc.GetCorrectionsAsync(d));
        });

        grp.MapGet("/occupancy", async (string? date, RtmReportService svc, HttpContext ctx) =>
        {
            if (Deny(ctx) is { } deny) return deny;
            var d = date != null && DateOnly.TryParse(date, out var parsed)
                ? parsed : DateOnly.FromDateTime(DateTime.Today);
            return Results.Ok(await svc.GetOccupancyAsync(d));
        });

        grp.MapPost("/mark-sent", async (MarkSentRequest req, RtmReportService svc, HttpContext ctx) =>
        {
            if (Deny(ctx) is { } deny) return deny;
            if (!DateOnly.TryParse(req.PeriodFrom, out var from) ||
                !DateOnly.TryParse(req.PeriodTo, out var to))
                return Results.BadRequest(new { error = "PeriodFrom and PeriodTo must be valid yyyy-MM-dd dates." });
            var (info, error) = await svc.MarkSentAsync(req.ReportType, from, to, ResolveActor(ctx));
            if (error != null) return Results.BadRequest(new { error });
            return Results.Ok(info);
        });

        static string ExcelHeaders(HttpContext ctx, string filename)
        {
            ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{filename}\"";
            return "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
        }

        grp.MapGet("/download/weekly", async (string? start, RtmReportService svc, HttpContext ctx) =>
        {
            if (Deny(ctx) is { } deny) return deny;
            var from = start != null && DateOnly.TryParse(start, out var d)
                ? d : RtmReportService.NextMonday();
            var to = from.AddDays(RtmReportService.WeeklyDays - 1);
            var bytes = await svc.ExportWeeklyToExcelAsync(from, ResolveActor(ctx));
            return Results.File(bytes, ExcelHeaders(ctx, $"WIC_Forecast_{from:yyyy-MM-dd}_to_{to:yyyy-MM-dd}.xlsx"));
        });

        grp.MapGet("/download/last-week", async (string? monday, RtmReportService svc, HttpContext ctx) =>
        {
            if (Deny(ctx) is { } deny) return deny;
            DateOnly from;
            if (monday != null && DateOnly.TryParse(monday, out var d)) from = d;
            else
            {
                var today = DateOnly.FromDateTime(DateTime.Today);
                var diff = ((int)today.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
                from = today.AddDays(-diff).AddDays(-7);
            }
            var to = from.AddDays(4);
            var bytes = await svc.ExportLastWeekToExcelAsync(from, ResolveActor(ctx));
            return Results.File(bytes, ExcelHeaders(ctx, $"WIC_Attendance_{from:yyyy-MM-dd}_to_{to:yyyy-MM-dd}.xlsx"));
        });

        grp.MapGet("/download/corrections", async (string? date, RtmReportService svc, HttpContext ctx) =>
        {
            if (Deny(ctx) is { } deny) return deny;
            var d = date != null && DateOnly.TryParse(date, out var parsed)
                ? parsed : DateOnly.FromDateTime(DateTime.Today);
            var corr = await svc.GetCorrectionsAsync(d);
            var bytes = await svc.ExportCorrectionsToExcelAsync(corr, ResolveActor(ctx), d);
            return Results.File(bytes, ExcelHeaders(ctx, $"WIC_Corrections_{d:yyyy-MM-dd}.xlsx"));
        });

        grp.MapGet("/download/occupancy", async (string? date, RtmReportService svc, HttpContext ctx) =>
        {
            if (Deny(ctx) is { } deny) return deny;
            var d = date != null && DateOnly.TryParse(date, out var parsed)
                ? parsed : DateOnly.FromDateTime(DateTime.Today);
            var occ = await svc.GetOccupancyAsync(d);
            var bytes = await svc.ExportOccupancyToExcelAsync(occ, d, ResolveActor(ctx));
            return Results.File(bytes, ExcelHeaders(ctx, $"WIC_Occupancy_{d:yyyy-MM-dd}.xlsx"));
        });
    }
}
