import { useEffect, useMemo, useState, type ReactNode } from "react"
import { useTranslation } from "react-i18next"
import { useQuery, useQueryClient } from "@tanstack/react-query"
import { Copy, Download, CheckCheck, CalendarDays, CalendarRange, ClipboardCheck, ListChecks } from "lucide-react"
import { apiFetch, downloadExcel } from "../api/client"

// ── API types (camelCase, as serialised by the backend) ───────────────────────

interface RtmPlanAgent { employeeId: string; name: string; start: string | null; end: string | null }
interface RtmPlanDay { date: string; status: "CLOSED" | "UNCOVERED" | "COVERED"; agents: RtmPlanAgent[] }
interface RtmLocationPlan { locationCode: string; city: string; displayName: string; country: string; days: RtmPlanDay[]; fullAddress: string | null; openingHours: string }
interface RtmPlanResponse { startDate: string; endDate: string; locations: RtmLocationPlan[] }

interface RtmPresentAgent { employeeId: string; name: string; checkIn: string | null; checkOut: string | null }
interface RtmAttendanceDay {
  date: string
  status: "CLOSED" | "NOT_PRESENT" | "PRESENT"
  present: RtmPresentAgent[]
  plannedAbsent: string[]
}
interface RtmLocationAttendance {
  locationCode: string; city: string; displayName: string; country: string
  openDays: number; daysWithPresence: number; days: RtmAttendanceDay[]; fullAddress: string | null
  openingHours: string
}
interface RtmAttendanceResponse { startDate: string; endDate: string; locations: RtmLocationAttendance[] }

interface RtmSnapshotInfo { reportType: string; periodFrom: string | null; periodTo: string | null; createdAt: string | null; createdBy: string | null }
interface RtmCorrectionLine { name: string; time: string | null }
interface RtmCorrectionRow {
  date: string; locationCode: string; location: string
  before: string; now: string
  beforeLines: RtmCorrectionLine[]; nowLines: RtmCorrectionLine[]
}
interface RtmWeeklyResponse { plan: RtmPlanResponse; lastWeeklySent: RtmSnapshotInfo | null }
interface RtmCorrectionsResponse { noWeeklySent: boolean; lastSent: RtmSnapshotInfo | null; changes: RtmCorrectionRow[] }

interface RtmOccupancyAgent { employeeId: string; name: string; start: string | null; end: string | null }
interface RtmOccupancyLocation { locationCode: string; displayName: string; city: string; agents: RtmOccupancyAgent[]; minRequired: number }
interface RtmOccupancyResponse { date: string; openLocationCount: number; engineerCount: number; locations: RtmOccupancyLocation[]; uncovered: string[]; notes: string[] }

type Tab = "weekly" | "corrections" | "lastWeek" | "occupancy"

// ── Local-date helpers (server runs Europe/Berlin) ────────────────────────────

function localDate(d: Date): string {
  const y = d.getFullYear()
  const m = String(d.getMonth() + 1).padStart(2, "0")
  const day = String(d.getDate()).padStart(2, "0")
  return `${y}-${m}-${day}`
}
function addDays(dateStr: string, n: number): string {
  const d = new Date(dateStr + "T00:00:00")
  d.setDate(d.getDate() + n)
  return localDate(d)
}
function lastMonday(): string {
  const t = new Date()
  const dow = (t.getDay() + 6) % 7 // Mon=0 … Sun=6
  const d = new Date(t)
  d.setDate(t.getDate() - dow - 7)
  return localDate(d)
}
function nextMonday(): string {
  const t = new Date()
  const dow = (t.getDay() + 6) % 7 // Mon=0 … Sun=6
  const days = dow === 0 ? 7 : 7 - dow
  const d = new Date(t)
  d.setDate(t.getDate() + days)
  return localDate(d)
}
function todayStr(): string {
  return localDate(new Date())
}
// Monday..Friday of the current week (the week that today falls in).
function currentWeekWorkdays(): string[] {
  const t = new Date()
  const dow = (t.getDay() + 6) % 7 // Mon=0 … Sun=6
  const monday = new Date(t)
  monday.setDate(t.getDate() - dow)
  return [0, 1, 2, 3, 4].map(i => {
    const d = new Date(monday)
    d.setDate(monday.getDate() + i)
    return localDate(d)
  })
}

const WEEKDAYS_EN = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"]
const WEEKDAYS_DE = ["So", "Mo", "Di", "Mi", "Do", "Fr", "Sa"]
// "Mon 23.11." (EN) / "Mo 23.11." (DE)
function dayHeader(dateStr: string, de = false): string {
  const d = new Date(dateStr + "T00:00:00")
  const wd = (de ? WEEKDAYS_DE : WEEKDAYS_EN)[d.getDay()]
  const dd = String(d.getDate()).padStart(2, "0")
  const mm = String(d.getMonth() + 1).padStart(2, "0")
  return `${wd} ${dd}.${mm}.`
}
// "Mon 23.11.2026" (EN) / "Mo 23.11.2026" (DE) — the occupancy title date (with year).
function occTitleDate(dateStr: string, de = false): string {
  const d = new Date(dateStr + "T00:00:00")
  const wd = (de ? WEEKDAYS_DE : WEEKDAYS_EN)[d.getDay()]
  const dd = String(d.getDate()).padStart(2, "0")
  const mm = String(d.getMonth() + 1).padStart(2, "0")
  return `${wd} ${dd}.${mm}.${d.getFullYear()}`
}

// Workdays (Mon–Fri) are always shown; a weekend day is shown only if at least one
// location is open that day. Returns the visible dates in order.
function visibleDays(locations: { days: RtmPlanDay[] }[]): string[] {
  const first = locations[0]
  if (!first || first.days.length === 0) return []
  return first.days
    .filter(d => {
      const dow = new Date(d.date + "T00:00:00").getDay()
      if (dow >= 1 && dow <= 5) return true
      return locations.some(loc => loc.days.some(x => x.date === d.date && x.status !== "CLOSED"))
    })
    .map(d => d.date)
}

// Column descriptors for the weekly forecast: null = the week-1/week-2 separator.
function dayColumns(locations: { days: RtmPlanDay[] }[]): (string | null)[] {
  const dates = visibleDays(locations)
  const start = dates[0]
  const week2 = start ? addDays(start, 7) : null
  const cols: (string | null)[] = []
  let inserted = false
  for (const d of dates) {
    if (!inserted && week2 && d >= week2) { cols.push(null); inserted = true }
    cols.push(d)
  }
  return cols
}

// "City – Street" (no raw LocationCode), mirroring the backend Excel export.
function streetOf(locationCode: string): string | null {
  const parts = locationCode.split("~")
  return parts.length >= 4 && parts[3].trim() ? parts[3].trim() : null
}
function locationLabel(loc: { locationCode: string; fullAddress?: string | null; city: string; displayName: string }): string {
  const street = loc.fullAddress?.trim() ? loc.fullAddress.trim() : streetOf(loc.locationCode)
  const city = loc.city?.trim() ? loc.city : loc.displayName
  return street ? `${city} – ${street}` : city
}
// Corrections rows carry only City + LocationCode (no FullAddress), so derive the street
// from the code — "City – Street", no raw LocationCode (mirrors locationLabel above).
function correctionLocationLabel(c: RtmCorrectionRow): string {
  const street = streetOf(c.locationCode)
  const city = (c.location || "").trim()
  return street ? `${city} – ${street}` : city || c.locationCode
}
function correctionNames(lines: RtmCorrectionLine[]): string {
  return lines.map(l => l.name).join("\n")
}
function correctionTimes(lines: RtmCorrectionLine[]): string {
  return lines.map(l => l.time ?? "").join("\n")
}

// ── Canonical cell text (mirrors the backend so the email/Excel text matches) ─

function planCellText(day: RtmPlanDay): string {
  if (day.status === "CLOSED") return "Closed"
  if (day.status === "UNCOVERED") return "Uncovered"
  return day.agents.map(a => (a.start && a.end ? `${a.name} ${a.start}–${a.end}` : a.name)).join("\n")
}
function attendanceCellText(day: RtmAttendanceDay): string {
  if (day.status === "CLOSED") return "Closed"
  if (day.status === "NOT_PRESENT") return "Not present"
  const lines: string[] = []
  for (const p of day.present) {
    const time = p.checkIn ? (p.checkOut ? `${p.checkIn}–${p.checkOut}` : p.checkIn) : null
    lines.push(time ? `${p.name} ${time}` : p.name)
  }
  for (const n of day.plannedAbsent) lines.push(`Planned: ${n}`)
  return lines.join("\n")
}

// ── Clipboard (HTML table suitable for Outlook, with a plain-text fallback) ───

async function copyForEmail(html: string, plain: string): Promise<boolean> {
  let ok = false
  try {
    if (navigator.clipboard?.write && typeof ClipboardItem !== "undefined") {
      await navigator.clipboard.write([
        new ClipboardItem({
          "text/html": new Blob([html], { type: "text/html" }),
          "text/plain": new Blob([plain], { type: "text/plain" }),
        }),
      ])
      ok = true
    }
  } catch { ok = false }
  if (!ok) {
    try {
      const ta = document.createElement("textarea")
      ta.value = plain
      ta.style.position = "fixed"
      ta.style.left = "-9999px"
      document.body.appendChild(ta)
      ta.select()
      ok = document.execCommand("copy")
      document.body.removeChild(ta)
    } catch { ok = false }
  }
  return ok
}

// Same palette as the Excel export so the pasted table matches the download.
const EMAIL_HEADER_BG = "#1F4E79"
const EMAIL_CLOSED_BG = "#E7E6E6"
const EMAIL_CLOSED_FG = "#595959"
const EMAIL_UNCOVERED_BG = "#F8CBAD"
const EMAIL_UNCOVERED_FG = "#C00000"
const EMAIL_ALT_BG = "#DDEBF7"
const EMAIL_NOW_BG = "#FFF2CC"

const cellStyle = "border:1px solid #BFBFBF;padding:4px 8px;vertical-align:top;font-family:Arial,sans-serif;font-size:12px;"
const headStyle = cellStyle + `background:${EMAIL_HEADER_BG};color:#ffffff;font-weight:bold;text-align:center;`

interface EmailCell { text: string; bg?: string; fg?: string; bold?: boolean; italic?: boolean }

function cellHtml(c: EmailCell): string {
  let s = cellStyle
  if (c.bg) s += `background:${c.bg};`
  if (c.fg) s += `color:${c.fg};`
  if (c.bold) s += "font-weight:bold;"
  if (c.italic) s += "font-style:italic;"
  return `<td style="${s}">${escapeHtml(c.text)}</td>`
}

function buildReportTable(headers: string[], rows: EmailCell[][]): { html: string; plain: string } {
  const html = [
    '<table style="border-collapse:collapse;width:100%;">',
    "<thead><tr>" + headers.map(h => `<th style="${headStyle}">${escapeHtml(h)}</th>`).join("") + "</tr></thead>",
    "<tbody>",
    ...rows.map(r => "<tr>" + r.map(cellHtml).join("") + "</tr>"),
    "</tbody></table>",
  ].join("")
  const plain = [headers.join("\t"), ...rows.map(r => r.map(c => c.text).join("\t"))].join("\n")
  return { html, plain }
}

function escapeHtml(s: string): string {
  return s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/\n/g, "<br/>")
}

function planEmailCell(day: RtmPlanDay | undefined, parity: number): EmailCell {
  if (!day || day.status === "CLOSED") return { text: "Closed", bg: EMAIL_CLOSED_BG, fg: EMAIL_CLOSED_FG }
  if (day.status === "UNCOVERED") return { text: "Uncovered", bg: EMAIL_UNCOVERED_BG, fg: EMAIL_UNCOVERED_FG, bold: true }
  const text = planCellText(day)
  return parity % 2 === 0 ? { text } : { text, bg: EMAIL_ALT_BG }
}

function attendanceEmailCell(day: RtmAttendanceDay | undefined, parity: number): EmailCell {
  if (!day || day.status === "CLOSED") return { text: "Closed", bg: EMAIL_CLOSED_BG, fg: EMAIL_CLOSED_FG }
  if (day.status === "NOT_PRESENT") return { text: "Not present", bg: EMAIL_UNCOVERED_BG, fg: EMAIL_UNCOVERED_FG, bold: true }
  const text = attendanceCellText(day)
  return parity % 2 === 0 ? { text } : { text, bg: EMAIL_ALT_BG }
}

// ── Page ──────────────────────────────────────────────────────────────────────

export default function RtmReports() {
  const { t, i18n } = useTranslation()
  const qc = useQueryClient()
  const isDe = (i18n.resolvedLanguage ?? i18n.language ?? "en").toLowerCase().startsWith("de")

  const [tab, setTab] = useState<Tab>("weekly")
  const [startDate, setStartDate] = useState(() => nextMonday())
  const [monday, setMonday] = useState(() => lastMonday())
  const [corrDate, setCorrDate] = useState(() => todayStr())
  const [copyState, setCopyState] = useState<string | null>(null)
  const [marking, setMarking] = useState(false)
  const [occDate, setOccDate] = useState(() => todayStr())
  const [notesText, setNotesText] = useState("")

  const weekly = useQuery<RtmWeeklyResponse>({
    queryKey: ["rtm-weekly", startDate],
    queryFn: () => apiFetch<RtmWeeklyResponse>(`/api/rtm-reports/weekly?start=${startDate}`),
    staleTime: 60_000,
  })

  const corrections = useQuery<RtmCorrectionsResponse>({
    queryKey: ["rtm-corrections", corrDate],
    queryFn: () => apiFetch<RtmCorrectionsResponse>(`/api/rtm-reports/corrections?date=${corrDate}`),
    staleTime: 60_000,
    enabled: tab === "corrections",
  })

  const lastWeek = useQuery<RtmAttendanceResponse>({
    queryKey: ["rtm-last-week", monday],
    queryFn: () => apiFetch<RtmAttendanceResponse>(`/api/rtm-reports/last-week?monday=${monday}`),
    staleTime: 60_000,
    enabled: tab === "lastWeek",
  })

  const occupancy = useQuery<RtmOccupancyResponse>({
    queryKey: ["rtm-occupancy", occDate],
    queryFn: () => apiFetch<RtmOccupancyResponse>(`/api/rtm-reports/occupancy?date=${occDate}`),
    staleTime: 60_000,
    enabled: tab === "occupancy",
  })

  useEffect(() => {
    if (occupancy.data) setNotesText(occupancy.data.notes.join("\n"))
  }, [occupancy.data?.date])

  const flash = (msg: string) => {
    setCopyState(msg)
    window.setTimeout(() => setCopyState(null), 2500)
  }

  const doCopy = async (html: string, plain: string) => {
    const ok = await copyForEmail(html, plain)
    flash(ok ? t("rtmReports.copied") : t("rtmReports.copyFailed"))
  }

  const doMarkSent = async (reportType: "WEEKLY" | "DAILY", periodFrom: string, periodTo: string) => {
    setMarking(true)
    try {
      await apiFetch("/api/rtm-reports/mark-sent", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ reportType, periodFrom, periodTo }),
      })
      qc.invalidateQueries({ queryKey: ["rtm-weekly"] })
      qc.invalidateQueries({ queryKey: ["rtm-corrections"] })
      flash(t("rtmReports.markedSent"))
    } catch {
      flash(t("rtmReports.error"))
    } finally {
      setMarking(false)
    }
  }

  // ── Weekly forecast (two weeks) ─────────────────────────────────────────────
  const weeklyPlan = weekly.data?.plan
  const weeklyCols = useMemo(() => (weeklyPlan ? dayColumns(weeklyPlan.locations) : []), [weeklyPlan])
  const weeklyTable = useMemo(() => {
    if (!weeklyPlan) return null
    const headers = ["Location", "Opening hours"]
    for (const c of weeklyCols) headers.push(c === null ? "" : dayHeader(c, isDe))
    const rows: EmailCell[][] = weeklyPlan.locations.map((loc, ri) => {
      const row: EmailCell[] = [{ text: locationLabel(loc), bold: true }, { text: loc.openingHours }]
      for (const c of weeklyCols) {
        if (c === null) { row.push({ text: "" }); continue }
        row.push(planEmailCell(loc.days.find(x => x.date === c), ri))
      }
      return row
    })
    return buildReportTable(headers, rows)
  }, [weeklyPlan, weeklyCols, isDe])

  // ── Last week attendance ────────────────────────────────────────────────────
  const lastWeekTable = useMemo(() => {
    if (!lastWeek.data) return null
    const headers = ["Location", "Opening hours", ...(lastWeek.data.locations[0]?.days.map(d => dayHeader(d.date, isDe)) ?? []), "Open days", "Days with presence"]
    const rows: EmailCell[][] = lastWeek.data.locations.map((loc, ri) => [
      { text: locationLabel(loc), bold: true },
      { text: loc.openingHours },
      ...loc.days.map(d => attendanceEmailCell(d, ri)),
      { text: String(loc.openDays) },
      { text: String(loc.daysWithPresence) },
    ])
    return buildReportTable(headers, rows)
  }, [lastWeek.data, isDe])

  // ── Daily corrections ───────────────────────────────────────────────────────
  const correctionsTable = useMemo(() => {
    if (!corrections.data) return null
    const headers = ["Date", "Location", "Planned", "Opening hours", "Actual", "Opening hours"]
    const rows: EmailCell[][] = corrections.data.changes.map(c => [
      { text: c.date },
      { text: correctionLocationLabel(c), bold: true },
      { text: correctionNames(c.beforeLines) },
      { text: correctionTimes(c.beforeLines) },
      { text: correctionNames(c.nowLines), bg: EMAIL_NOW_BG },
      { text: correctionTimes(c.nowLines), bg: EMAIL_NOW_BG },
    ])
    return buildReportTable(headers, rows)
  }, [corrections.data])

  // ── Today's occupancy (daily RTM e-mail) ────────────────────────────────────
  const occupancyEmail = useMemo(() => {
    if (!occupancy.data) return null
    const occ = occupancy.data
    const title = `WIC Occupancy Overview – ${occTitleDate(occ.date)}`
    const summary = `Open locations: ${occ.openLocationCount} | Planned engineers: ${occ.engineerCount}`
    const headers = ["Location", "Assigned Engineer"]
    const rows: EmailCell[][] = occ.locations.flatMap(loc =>
      loc.agents.map(a => [{ text: loc.displayName }, { text: a.name }])
    )
    const table = buildReportTable(headers, rows)
    const coverage = occ.uncovered.length === 0 ? "All WICs are covered today." : `Uncovered: ${occ.uncovered.join(", ")}`
    const notes = notesText.trim() ? notesText : occ.notes.join("\n")
    const html =
      '<div style="font-family:Arial,sans-serif;">' +
      `<h3 style="margin:0 0 6px;">${escapeHtml(title)}</h3>` +
      `<p style="font-size:12px;margin:0 0 10px;">${escapeHtml(summary)}</p>` +
      table.html +
      `<p style="font-size:12px;font-weight:bold;margin:10px 0 4px;">${escapeHtml(coverage)}</p>` +
      `<p style="font-size:12px;margin:0;"><b>Following to be considered:</b><br/>${escapeHtml(notes)}</p>` +
      "</div>"
    const plain = [title, summary, "", table.plain, "", coverage, "", "Following to be considered:", notes].join("\n")
    return { html, plain }
  }, [occupancy.data, notesText])

  const inputCls = "bg-sunken border border-line-subtle text-ink py-[6px] px-[10px] rounded-[6px] text-[13px] outline-none focus:border-accent"

  const btnCls =
    "flex items-center gap-2 px-4 py-2 rounded-lg font-semibold text-sm transition-colors duration-fast " +
    "bg-raised border border-line-subtle text-ink hover:bg-hovered"

  const tabBtn = (id: Tab, label: string, icon: ReactNode) => (
    <button
      key={id}
      onClick={() => setTab(id)}
      className={[
        "flex items-center gap-2 px-4 py-2 rounded-lg text-sm font-medium transition-colors duration-fast",
        tab === id ? "bg-accent text-white" : "bg-raised border border-line-subtle text-ink hover:bg-hovered",
      ].join(" ")}
    >
      {icon}
      {label}
    </button>
  )

  // Separator cell between week 1 and week 2 in the on-screen table.
  const sepTh = (key: string) => (
    <th key={key} className="border-b border-line-subtle" style={{ width: 12, minWidth: 12, background: "rgb(var(--border-subtle))" }} />
  )
  const sepTd = (key: string) => (
    <td key={key} className="border-b border-line-subtle" style={{ width: 12, minWidth: 12, background: "rgb(var(--border-subtle))" }} />
  )

  return (
    <div className="space-y-5 py-2">
      {/* Header */}
      <div>
        <h1 className="text-xl font-semibold text-ink">{t("rtmReports.title")}</h1>
      </div>

      {/* Tabs */}
      <div className="flex flex-wrap gap-2">
        {tabBtn("weekly", t("rtmReports.tab.weekly"), <CalendarRange size={15} />)}
        {tabBtn("corrections", t("rtmReports.tab.corrections"), <ClipboardCheck size={15} />)}
        {tabBtn("lastWeek", t("rtmReports.tab.lastWeek"), <CalendarDays size={15} />)}
        {tabBtn("occupancy", t("rtmReports.tab.occupancy"), <ListChecks size={15} />)}
      </div>

      {/* Feedback */}
      {copyState && (
        <div className="bg-good-bg border border-good-bd text-good-fg rounded-lg px-4 py-2 text-sm">{copyState}</div>
      )}

      {/* ── Weekly forecast ── */}
      {tab === "weekly" && (
        <section className="space-y-3">
          <div className="bg-raised border border-line-subtle rounded-lg p-4 flex flex-wrap items-end gap-4">
            <div>
              <label className="block text-xs text-ink-muted mb-1">{t("rtmReports.startDate")}</label>
              <input type="date" value={startDate} onChange={e => setStartDate(e.target.value)} className={inputCls} />
            </div>
            <div className="flex gap-2">
              <button className={btnCls} onClick={() => weeklyTable && doCopy(weeklyTable.html, weeklyTable.plain)}>
                <Copy size={14} /> {t("rtmReports.copyEmail")}
              </button>
              <button className={btnCls} onClick={() => downloadExcel(`/api/rtm-reports/download/weekly?start=${startDate}`, `WIC_Forecast_${startDate}_to_${addDays(startDate, 13)}.xlsx`)}>
                <Download size={14} /> {t("rtmReports.downloadExcel")}
              </button>
              <button
                className="flex items-center gap-2 px-4 py-2 rounded-lg font-semibold text-sm transition-colors duration-fast bg-accent text-white disabled:opacity-50"
                disabled={marking}
                onClick={() => doMarkSent("WEEKLY", startDate, addDays(startDate, 13))}
              >
                <CheckCheck size={14} /> {t("rtmReports.markSent")}
              </button>
            </div>
            {weekly.data?.lastWeeklySent && (
              <div className="text-xs text-ink-soft ml-auto">
                {t("rtmReports.lastSent", {
                  when: weekly.data.lastWeeklySent?.createdAt ?? "",
                  who: weekly.data.lastWeeklySent?.createdBy ?? "—",
                })}
              </div>
            )}
          </div>

          {weekly.isLoading ? (
            <div className="text-ink-soft text-sm">{t("rtmReports.loading")}</div>
          ) : weekly.isError || !weeklyPlan ? (
            <div className="text-crit-fg text-sm">{t("rtmReports.error")}</div>
          ) : (
            <div className="bg-raised border border-line-subtle rounded-lg overflow-auto">
              <table className="w-full text-sm border-collapse min-w-[900px]">
                <thead>
                  <tr className="bg-sunken">
                    <th className="text-left px-3 py-2 text-xs uppercase tracking-wide text-ink-soft border-b border-line-subtle sticky left-0 bg-sunken">Location</th>
                    <th className="text-left px-3 py-2 text-xs uppercase tracking-wide text-ink-soft border-b border-line-subtle">Opening hours</th>
                    {weeklyCols.map((c, i) =>
                      c === null ? sepTh(`sep-${i}`) : (
                        <th key={c} className="px-2 py-2 text-xs font-medium text-ink-soft border-b border-line-subtle whitespace-nowrap">{dayHeader(c, isDe)}</th>
                      )
                    )}
                  </tr>
                </thead>
                <tbody>
                  {weeklyPlan.locations.map(loc => (
                    <tr key={loc.locationCode} className="border-b border-line-subtle">
                      <td className="px-3 py-2 text-ink font-medium whitespace-nowrap sticky left-0 bg-raised">
                        {loc.city} <span className="text-ink-muted font-mono text-xs">({loc.locationCode})</span>
                      </td>
                      <td className="px-3 py-2 text-ink whitespace-pre-line">
                        {loc.openingHours}
                      </td>
                      {weeklyCols.map((c, i) =>
                        c === null ? sepTd(`sep-${i}`) : (() => {
                          const d = loc.days.find(x => x.date === c)
                          return (
                            <td key={c} className="px-2 py-2 align-top">
                              {d?.status === "CLOSED" ? (
                                <span className="text-ink-muted">{t("rtmReports.closed")}</span>
                              ) : d?.status === "UNCOVERED" ? (
                                <span className="text-crit-fg font-semibold">{t("rtmReports.uncovered")}</span>
                              ) : (
                                <div className="space-y-0.5">
                                  {d?.agents.map(a => (
                                    <div key={a.employeeId} className="whitespace-nowrap">
                                      <span className="text-ink">{a.name}</span>{" "}
                                      {a.start && a.end && <span className="text-ink-soft font-mono text-xs">{a.start}–{a.end}</span>}
                                    </div>
                                  ))}
                                </div>
                              )}
                            </td>
                          )
                        })()
                      )}
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </section>
      )}

      {/* ── Daily corrections ── */}
      {tab === "corrections" && (
        <section className="space-y-3">
          <div className="bg-raised border border-line-subtle rounded-lg p-4 space-y-3">
            <div className="flex flex-wrap items-end gap-3">
              <div>
                <label className="block text-xs text-ink-muted mb-1">{t("rtmReports.day")}</label>
                <input type="date" value={corrDate} onChange={e => setCorrDate(e.target.value)} className={inputCls} />
              </div>
              <div className="flex flex-wrap gap-1.5">
                {currentWeekWorkdays().map(d => (
                  <button
                    key={d}
                    onClick={() => setCorrDate(d)}
                    className={[
                      "px-2.5 py-1.5 rounded-md text-xs font-medium border transition-colors duration-fast",
                      d === corrDate ? "bg-accent text-white border-accent" : "bg-raised border-line-subtle text-ink hover:bg-hovered",
                    ].join(" ")}
                  >
                    {dayHeader(d, isDe)}
                  </button>
                ))}
              </div>
            </div>
            <div className="flex flex-wrap items-center gap-3">
              <button className={btnCls} onClick={() => correctionsTable && doCopy(correctionsTable.html, correctionsTable.plain)} disabled={!correctionsTable}>
                <Copy size={14} /> {t("rtmReports.copyEmail")}
              </button>
              <button className={btnCls} onClick={() => downloadExcel(`/api/rtm-reports/download/corrections?date=${corrDate}`, `WIC_Corrections_${corrDate}.xlsx`)}>
                <Download size={14} /> {t("rtmReports.downloadExcel")}
              </button>
              {corrections.data && !corrections.data.noWeeklySent && (
                <button
                  className="flex items-center gap-2 px-4 py-2 rounded-lg font-semibold text-sm transition-colors duration-fast bg-accent text-white disabled:opacity-50"
                  disabled={marking}
                  onClick={() => doMarkSent("DAILY", corrDate, corrDate)}
                >
                  <CheckCheck size={14} /> {t("rtmReports.markSent")}
                </button>
              )}
              {corrections.data && corrections.data.lastSent && (
                <div className="text-xs text-ink-soft ml-auto">
                  {t("rtmReports.lastSent", {
                    when: corrections.data.lastSent.createdAt,
                    who: corrections.data.lastSent.createdBy ?? "—",
                  })}
                </div>
              )}
            </div>
          </div>

          {corrections.isLoading ? (
            <div className="text-ink-soft text-sm">{t("rtmReports.loading")}</div>
          ) : corrections.isError ? (
            <div className="text-crit-fg text-sm">{t("rtmReports.error")}</div>
          ) : corrections.data?.noWeeklySent ? (
            <div className="text-warn-fg text-sm font-medium">{t("rtmReports.sendWeeklyFirst")}</div>
          ) : corrections.data && corrections.data.changes.length === 0 ? (
            <div className="text-good-fg text-sm font-medium">
              {t("rtmReports.noChanges", { day: dayHeader(corrDate, isDe) })}
            </div>
          ) : (
            <div className="bg-raised border border-line-subtle rounded-lg overflow-auto">
              <table className="w-full text-sm border-collapse">
                <thead>
                  <tr className="bg-sunken">
                    <th className="text-left px-3 py-2 text-xs uppercase tracking-wide text-ink-soft border-b border-line-subtle">{t("rtmReports.date")}</th>
                    <th className="text-left px-3 py-2 text-xs uppercase tracking-wide text-ink-soft border-b border-line-subtle">{t("rtmReports.location")}</th>
                    <th className="text-left px-3 py-2 text-xs uppercase tracking-wide text-ink-soft border-b border-line-subtle">{t("rtmReports.plannedHeader")}</th>
                    <th className="text-left px-3 py-2 text-xs uppercase tracking-wide text-ink-soft border-b border-line-subtle">{t("rtmReports.openingHours")}</th>
                    <th className="text-left px-3 py-2 text-xs uppercase tracking-wide text-ink-soft border-b border-line-subtle">{t("rtmReports.actualHeader")}</th>
                    <th className="text-left px-3 py-2 text-xs uppercase tracking-wide text-ink-soft border-b border-line-subtle">{t("rtmReports.openingHours")}</th>
                  </tr>
                </thead>
                <tbody>
                  {corrections.data!.changes.map((c, i) => (
                    <tr key={i} className="border-b border-line-subtle">
                      <td className="px-3 py-2 font-mono whitespace-nowrap">{c.date}</td>
                      <td className="px-3 py-2">{correctionLocationLabel(c)}</td>
                      <td className="px-3 py-2 text-ink-muted whitespace-pre-line">{correctionNames(c.beforeLines)}</td>
                      <td className="px-3 py-2 text-ink-muted whitespace-pre-line font-mono text-xs">{correctionTimes(c.beforeLines)}</td>
                      <td className="px-3 py-2 text-warn-fg font-semibold whitespace-pre-line bg-warn-bg">{correctionNames(c.nowLines)}</td>
                      <td className="px-3 py-2 text-warn-fg font-semibold whitespace-pre-line bg-warn-bg font-mono text-xs">{correctionTimes(c.nowLines)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </section>
      )}

      {/* ── Last week attendance ── */}
      {tab === "lastWeek" && (
        <section className="space-y-3">
          <div className="bg-raised border border-line-subtle rounded-lg p-4 flex flex-wrap items-end gap-4">
            <div>
              <label className="block text-xs text-ink-muted mb-1">{t("rtmReports.week")}</label>
              <input type="date" value={monday} onChange={e => setMonday(e.target.value)} className={inputCls} />
            </div>
            <div className="flex gap-2">
              <button className={btnCls} onClick={() => lastWeekTable && doCopy(lastWeekTable.html, lastWeekTable.plain)}>
                <Copy size={14} /> {t("rtmReports.copyEmail")}
              </button>
              <button className={btnCls} onClick={() => downloadExcel(`/api/rtm-reports/download/last-week?monday=${monday}`, `WIC_Attendance_${monday}_to_${addDays(monday, 4)}.xlsx`)}>
                <Download size={14} /> {t("rtmReports.downloadExcel")}
              </button>
            </div>
          </div>

          {lastWeek.isLoading ? (
            <div className="text-ink-soft text-sm">{t("rtmReports.loading")}</div>
          ) : lastWeek.isError || !lastWeek.data ? (
            <div className="text-crit-fg text-sm">{t("rtmReports.error")}</div>
          ) : (
            <div className="bg-raised border border-line-subtle rounded-lg overflow-auto">
              <table className="w-full text-sm border-collapse min-w-[900px]">
                <thead>
                  <tr className="bg-sunken">
                    <th className="text-left px-3 py-2 text-xs uppercase tracking-wide text-ink-soft border-b border-line-subtle sticky left-0 bg-sunken">Location</th>
                    <th className="text-left px-3 py-2 text-xs uppercase tracking-wide text-ink-soft border-b border-line-subtle">Opening hours</th>
                    {lastWeek.data.locations[0]?.days.map(d => (
                      <th key={d.date} className="px-2 py-2 text-xs font-medium text-ink-soft border-b border-line-subtle whitespace-nowrap">{dayHeader(d.date, isDe)}</th>
                    ))}
                    <th className="px-2 py-2 text-xs font-medium text-ink-soft border-b border-line-subtle">{t("rtmReports.openDays")}</th>
                    <th className="px-2 py-2 text-xs font-medium text-ink-soft border-b border-line-subtle">{t("rtmReports.daysWithPresence")}</th>
                  </tr>
                </thead>
                <tbody>
                  {lastWeek.data.locations.map(loc => (
                    <tr key={loc.locationCode} className="border-b border-line-subtle">
                      <td className="px-3 py-2 text-ink font-medium whitespace-nowrap sticky left-0 bg-raised">
                        {loc.city} <span className="text-ink-muted font-mono text-xs">({loc.locationCode})</span>
                      </td>
                      <td className="px-3 py-2 text-ink whitespace-pre-line">
                        {loc.openingHours}
                      </td>
                      {loc.days.map(d => (
                        <td key={d.date} className="px-2 py-2 align-top">
                          {d.status === "CLOSED" ? (
                            <span className="text-ink-muted">{t("rtmReports.closed")}</span>
                          ) : d.status === "NOT_PRESENT" ? (
                            <span className="text-crit-fg font-semibold">{t("rtmReports.notPresent")}</span>
                          ) : (
                            <div className="space-y-1">
                              {d.present.map(p => (
                                <div key={p.employeeId} className="whitespace-nowrap">
                                  <span className="text-ink font-medium">{p.name}</span>{" "}
                                  {p.checkIn && (
                                    <span className="text-ink-soft font-mono text-xs">{p.checkIn}{p.checkOut ? `–${p.checkOut}` : ""}</span>
                                  )}
                                </div>
                              ))}
                              {d.plannedAbsent.map(n => (
                                <div key={n} className="text-ink-muted text-xs whitespace-nowrap italic">{t("rtmReports.planned", { name: n })}</div>
                              ))}
                            </div>
                          )}
                        </td>
                      ))}
                      <td className="px-2 py-2 text-center font-mono text-ink">{loc.openDays}</td>
                      <td className="px-2 py-2 text-center font-mono text-ink">{loc.daysWithPresence}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </section>
      )}

      {/* ── Today's occupancy ── */}
      {tab === "occupancy" && (
        <section className="space-y-3">
          <div className="bg-raised border border-line-subtle rounded-lg p-4 flex flex-wrap items-end gap-4">
            <div>
              <label className="block text-xs text-ink-muted mb-1">{t("rtmReports.day")}</label>
              <input type="date" value={occDate} onChange={e => setOccDate(e.target.value)} className={inputCls} />
            </div>
            <div className="flex gap-2">
              <button className={btnCls} onClick={() => occupancyEmail && doCopy(occupancyEmail.html, occupancyEmail.plain)} disabled={!occupancyEmail}>
                <Copy size={14} /> {t("rtmReports.copyEmail")}
              </button>
              <button className={btnCls} onClick={() => downloadExcel(`/api/rtm-reports/download/occupancy?date=${occDate}`, `WIC_Occupancy_${occDate}.xlsx`)}>
                <Download size={14} /> {t("rtmReports.downloadExcel")}
              </button>
            </div>
          </div>

          {occupancy.isLoading ? (
            <div className="text-ink-soft text-sm">{t("rtmReports.loading")}</div>
          ) : occupancy.isError || !occupancy.data ? (
            <div className="text-crit-fg text-sm">{t("rtmReports.error")}</div>
          ) : (
            <>
              <h2 className="text-lg font-semibold text-ink">
                {t("rtmReports.occupancyTitle")} – {occTitleDate(occupancy.data.date, isDe)}
              </h2>

              <div className="flex items-center gap-6">
                <div>
                  <div className="text-2xl font-bold text-ink font-mono">{occupancy.data.openLocationCount}</div>
                  <div className="text-xs text-ink-muted">{t("rtmReports.openLocations")}</div>
                </div>
                <div className="text-2xl font-bold text-ink-muted">|</div>
                <div>
                  <div className="text-2xl font-bold text-ink font-mono">{occupancy.data.engineerCount}</div>
                  <div className="text-xs text-ink-muted">{t("rtmReports.plannedEngineers")}</div>
                </div>
              </div>

              <div className="bg-raised border border-line-subtle rounded-lg overflow-auto">
                <table className="w-full text-sm border-collapse">
                  <thead>
                    <tr className="bg-sunken">
                      <th className="text-left px-3 py-2 text-xs uppercase tracking-wide text-ink-soft border-b border-line-subtle">{t("rtmReports.location")}</th>
                      <th className="text-left px-3 py-2 text-xs uppercase tracking-wide text-ink-soft border-b border-line-subtle">{t("rtmReports.assignedEngineer")}</th>
                    </tr>
                  </thead>
                  <tbody>
                    {occupancy.data.locations.flatMap(loc =>
                      loc.agents.map(a => (
                        <tr key={`${loc.locationCode}-${a.employeeId}`} className="border-b border-line-subtle">
                          <td className="px-3 py-2 text-ink font-medium">{loc.displayName}</td>
                          <td className="px-3 py-2 text-ink">{a.name}</td>
                        </tr>
                      ))
                    )}
                  </tbody>
                </table>
              </div>

              <div className={occupancy.data.uncovered.length === 0 ? "text-good-fg text-sm font-medium" : "text-warn-fg text-sm font-medium"}>
                {occupancy.data.uncovered.length === 0
                  ? t("rtmReports.allCovered")
                  : t("rtmReports.uncoveredLine", { locations: occupancy.data.uncovered.join(", ") })}
              </div>

              <div className="space-y-1">
                <label className="block text-xs text-ink-muted">{t("rtmReports.followingToConsider")}</label>
                <textarea
                  className="w-full bg-sunken border border-line-subtle text-ink rounded-[6px] p-3 text-[13px] min-h-[120px] outline-none focus:border-accent"
                  value={notesText}
                  onChange={e => setNotesText(e.target.value)}
                />
              </div>
            </>
          )}
        </section>
      )}
    </div>
  )
}
