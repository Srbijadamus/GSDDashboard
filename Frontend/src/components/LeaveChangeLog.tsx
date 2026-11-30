import { useState } from "react"
import { useQuery } from "@tanstack/react-query"
import { useTranslation } from "react-i18next"
import { apiFetch } from "../api/client"

interface ChangeLogEntry {
  id: number
  employeeId: string | null
  employeeName: string | null
  firstDay: string
  lastDay: string
  changeType: "created" | "updated" | "deleted"
  changedBy: string | null
  changedByName: string | null
  changedAt: string
}

interface ChangeLogUser {
  kid: string
  name: string | null
}

const TYPE_STYLE: Record<string, { bg: string; fg: string }> = {
  created: { bg: "rgb(var(--st-good-bg))", fg: "rgb(var(--st-good-solid))" },
  updated: { bg: "rgb(var(--st-info-bg))", fg: "rgb(var(--st-info-solid))" },
  deleted: { bg: "rgb(var(--st-crit-bg))", fg: "rgb(var(--st-crit-solid))" },
}

const todayStr = () => new Date().toISOString().slice(0, 10)

/**
 * Shared "Change log" tab for the Sick Leave and Vacations pages (DEV/RTM).
 * Lists created/updated/deleted events from the LeaveChangeLog table, filterable
 * by date (default today) and by user.
 */
export function LeaveChangeLog({ endpoint }: { endpoint: "sickleave" | "vacations" }) {
  const { t } = useTranslation()
  const [date, setDate] = useState(todayStr)
  const [user, setUser] = useState("")

  const { data: users } = useQuery({
    queryKey: [`${endpoint}-changelog-users`],
    queryFn: () => apiFetch<ChangeLogUser[]>(`/api/${endpoint}/changelog/users`),
    staleTime: 60_000,
  })

  const { data: entries, isLoading } = useQuery({
    queryKey: [`${endpoint}-changelog`, date, user],
    queryFn: () =>
      apiFetch<ChangeLogEntry[]>(
        `/api/${endpoint}/changelog?from=${date}&to=${date}${user ? `&user=${encodeURIComponent(user)}` : ""}`
      ),
  })

  const typeLabel = (ct: string) =>
    ct === "created" ? t("changeLog.typeCreated")
    : ct === "updated" ? t("changeLog.typeUpdated")
    : ct === "deleted" ? t("changeLog.typeDeleted")
    : ct

  const whoOf = (e: ChangeLogEntry) => e.changedByName ?? e.changedBy ?? "—"
  const empOf = (e: ChangeLogEntry) => e.employeeName ?? e.employeeId ?? "—"
  const periodOf = (e: ChangeLogEntry) =>
    e.lastDay >= "2099-01-01" ? `${e.firstDay} – open` : `${e.firstDay} – ${e.lastDay}`

  const inputCls = "bg-raised border border-line-subtle text-ink"
  const inputStyle: React.CSSProperties = {
    padding: "6px 10px", borderRadius: 6, fontSize: 12, outline: "none",
  }

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 12 }}>
      <div style={{ display: "flex", gap: 10, flexWrap: "wrap", alignItems: "flex-end" }}>
        <div>
          <div className="text-ink-soft" style={{ fontSize: 10, marginBottom: 4, textTransform: "uppercase", letterSpacing: ".07em" }}>
            {t("changeLog.filterDate")}
          </div>
          <input type="date" value={date} onChange={e => setDate(e.target.value)} className={inputCls} style={inputStyle} />
        </div>
        <div>
          <div className="text-ink-soft" style={{ fontSize: 10, marginBottom: 4, textTransform: "uppercase", letterSpacing: ".07em" }}>
            {t("changeLog.filterUser")}
          </div>
          <select value={user} onChange={e => setUser(e.target.value)} className={inputCls} style={{ ...inputStyle, minWidth: 180 }}>
            <option value="">{t("changeLog.allUsers")}</option>
            {(users ?? []).map(u => (
              <option key={u.kid} value={u.kid}>{u.name ?? u.kid}</option>
            ))}
          </select>
        </div>
      </div>

      <div style={{ borderRadius: 8, overflow: "hidden" }} className="bg-raised border border-line-subtle">
        <div style={{ overflowX: "auto" }}>
          <table style={{ width: "100%", borderCollapse: "collapse", fontSize: 12 }}>
            <thead>
              <tr className="bg-sunken">
                {[t("changeLog.time"), t("changeLog.who"), t("changeLog.employee"), t("changeLog.period"), t("changeLog.type")].map(h => (
                  <th key={h} className="text-ink-soft border-b border-line-subtle"
                    style={{ padding: "9px 12px", textAlign: "left", fontSize: 10, fontWeight: 600, textTransform: "uppercase", letterSpacing: ".07em", whiteSpace: "nowrap" }}>
                    {h}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {isLoading && (
                <tr><td colSpan={5} style={{ padding: 24, textAlign: "center" }} className="text-ink-soft">…</td></tr>
              )}
              {!isLoading && (entries ?? []).length === 0 && (
                <tr><td colSpan={5} style={{ padding: 24, textAlign: "center" }} className="text-ink-soft">{t("changeLog.empty")}</td></tr>
              )}
              {(entries ?? []).map(e => {
                const tone = TYPE_STYLE[e.changeType] ?? TYPE_STYLE.updated
                return (
                  <tr key={e.id} className="border-b border-line-subtle">
                    <td className="font-mono text-ink-muted" style={{ padding: "8px 12px", whiteSpace: "nowrap" }}>{e.changedAt}</td>
                    <td style={{ padding: "8px 12px" }}>{whoOf(e)}</td>
                    <td style={{ padding: "8px 12px", fontWeight: 500 }}>{empOf(e)}</td>
                    <td className="font-mono text-ink-muted" style={{ padding: "8px 12px", whiteSpace: "nowrap" }}>{periodOf(e)}</td>
                    <td style={{ padding: "8px 12px" }}>
                      <span style={{ fontSize: 10, fontWeight: 700, textTransform: "uppercase", background: tone.bg, color: tone.fg, padding: "2px 8px", borderRadius: 4 }}>
                        {typeLabel(e.changeType)}
                      </span>
                    </td>
                  </tr>
                )
              })}
            </tbody>
          </table>
        </div>
        <div className="font-mono text-ink-soft border-t border-line-subtle" style={{ padding: "8px 12px", fontSize: 11 }}>
          {(entries ?? []).length} change(s)
        </div>
      </div>
    </div>
  )
}
