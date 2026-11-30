import { useState } from "react"
import type { CSSProperties, FormEvent } from "react"
import { useTranslation } from "react-i18next"
import { useQuery } from "@tanstack/react-query"

const GROUPS = ["WIC", "VOICE", "VWIC", "BO"]
const ROLES = ["MAIN", "BACKUP", "REGIONAL"]

async function apiJson(path: string, options?: RequestInit): Promise<any> {
  const res = await fetch(path, options)
  if (!res.ok) {
    let msg = `API error ${res.status}`
    try { const b = await res.json(); if (b?.error) msg = b.error } catch { /* ignore */ }
    throw new Error(msg)
  }
  return res.json()
}

const fieldStyle: CSSProperties = {
  width: "100%", padding: "7px 12px", borderRadius: 6, fontSize: 13, outline: "none",
}
const labelStyle: React.CSSProperties = {
  display: "block", fontSize: 11, fontWeight: 600, textTransform: "uppercase",
  letterSpacing: ".05em", marginBottom: 4,
}

interface WicCenter {
  id: number
  city: string
  location?: string
}

interface KioskAgentSearchResult {
  id: number
  windows_username: string
  first_name: string
  last_name: string
  full_name: string
  team_leader: string
  agent_group: string | null
  employee_id: string | null
  engagement: string | null
  infosys_email: string | null
  eon_email: string | null
  active: boolean
  wic_centers: { id: number; city: string; location?: string; role: string }[]
}

function NewAgentCard() {
  const { t } = useTranslation()
  const [username, setUsername] = useState("")
  const [firstName, setFirstName] = useState("")
  const [lastName, setLastName] = useState("")
  const [teamLead, setTeamLead] = useState("")
  const [group, setGroup] = useState("")
  const [employeeId, setEmployeeId] = useState("")
  const [engagement, setEngagement] = useState("")
  const [infosysEmail, setInfosysEmail] = useState("")
  const [eonEmail, setEonEmail] = useState("")
  const [centers, setCenters] = useState<number[]>([])
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const [done, setDone] = useState("")

  const { data: wicCenters } = useQuery<WicCenter[]>({
    queryKey: ["kiosk-wic-centers"],
    queryFn: () => apiJson("/api/kiosk-tools/wic-centers"),
  })

  function toggleCenter(id: number) {
    setCenters(prev => prev.includes(id) ? prev.filter(x => x !== id) : [...prev, id])
  }

  async function submit(ev: FormEvent) {
    ev.preventDefault()
    setBusy(true); setError(""); setDone("")
    try {
      await apiJson("/api/kiosk-tools/agent", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          windowsUsername: username, firstName, lastName, teamLead, agentGroup: group,
          employeeId: employeeId || null, engagement: engagement || null,
          infosysEmail: infosysEmail || null, eonEmail: eonEmail || null,
          wicCenters: centers,
        }),
      })
      setDone(t("kioskTools.agentCreated"))
      setUsername(""); setFirstName(""); setLastName(""); setTeamLead(""); setGroup("")
      setEmployeeId(""); setEngagement(""); setInfosysEmail(""); setEonEmail(""); setCenters([])
    } catch (e: any) {
      setError(e?.message ?? t("kioskTools.error"))
    } finally {
      setBusy(false)
    }
  }

  return (
    <form onSubmit={submit} className="bg-raised border border-line-subtle" style={{ borderRadius: 10, padding: 20, display: "flex", flexDirection: "column", gap: 12 }}>
      <h2 className="text-ink" style={{ fontSize: 15, fontWeight: 600, margin: 0 }}>{t("kioskTools.newAgent")}</h2>

      <div style={{ display: "grid", gridTemplateColumns: "1fr 1fr", gap: 12 }}>
        <div>
          <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.windowsUsername")} *</label>
          <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={username} onChange={e => setUsername(e.target.value)} />
        </div>
        <div>
          <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.group")} *</label>
          <select className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={group} onChange={e => setGroup(e.target.value)}>
            <option value="">{t("kioskTools.selectGroup")}</option>
            {GROUPS.map(g => <option key={g} value={g}>{g}</option>)}
          </select>
        </div>
        <div>
          <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.firstName")} *</label>
          <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={firstName} onChange={e => setFirstName(e.target.value)} />
        </div>
        <div>
          <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.lastName")} *</label>
          <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={lastName} onChange={e => setLastName(e.target.value)} />
        </div>
        <div>
          <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.teamLead")} *</label>
          <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={teamLead} onChange={e => setTeamLead(e.target.value)} />
        </div>
        <div>
          <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.employeeId")}</label>
          <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={employeeId} onChange={e => setEmployeeId(e.target.value)} />
        </div>
        <div>
          <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.engagement")}</label>
          <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} placeholder="Full Time / Chat / SME" value={engagement} onChange={e => setEngagement(e.target.value)} />
        </div>
        <div>
          <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.infosysEmail")}</label>
          <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={infosysEmail} onChange={e => setInfosysEmail(e.target.value)} />
        </div>
        <div>
          <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.eonEmail")}</label>
          <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={eonEmail} onChange={e => setEonEmail(e.target.value)} />
        </div>
      </div>

      <div>
        <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.wicCenters")}</label>
        <div style={{ display: "flex", flexWrap: "wrap", gap: 8 }}>
          {(wicCenters?.length
            ? wicCenters
            : []).map((c: WicCenter) => (
              <label key={c.id} className="text-ink-soft" style={{ display: "flex", alignItems: "center", gap: 6, fontSize: 12, padding: "4px 10px", borderRadius: 6, background: "rgb(var(--surface-sunken))", cursor: "pointer" }}>
                <input type="checkbox" checked={centers.includes(c.id)} onChange={() => toggleCenter(c.id)} />
                <span>{c.city}{c.location ? ` — ${c.location}` : ""}</span>
              </label>
            ))}
          {!wicCenters?.length && <span className="text-ink-muted" style={{ fontSize: 12 }}>{t("kioskTools.noWicCenters")}</span>}
        </div>
      </div>

      {error && <p style={{ color: "rgb(var(--st-warn-fg))", fontSize: 12, margin: 0 }}>{error}</p>}
      {done && <p style={{ color: "rgb(var(--st-good-fg))", fontSize: 12, margin: 0 }}>{done}</p>}

      <div>
        <button type="submit" disabled={busy} style={{ padding: "8px 18px", borderRadius: 6, fontSize: 13, fontWeight: 600, border: "none", cursor: "pointer", background: "rgb(var(--action-solid))", color: "rgb(var(--action-fg))", opacity: busy ? 0.6 : 1 }}>
          {busy ? t("kioskTools.creating") : t("kioskTools.create")}
        </button>
      </div>
    </form>
  )
}

function EditAgentCard() {
  const { t } = useTranslation()
  const [query, setQuery] = useState("")
  const [searching, setSearching] = useState(false)
  const [results, setResults] = useState<KioskAgentSearchResult[]>([])
  const [selected, setSelected] = useState<KioskAgentSearchResult | null>(null)

  const [firstName, setFirstName] = useState("")
  const [lastName, setLastName] = useState("")
  const [teamLead, setTeamLead] = useState("")
  const [group, setGroup] = useState("")
  const [employeeId, setEmployeeId] = useState("")
  const [engagement, setEngagement] = useState("")
  const [infosysEmail, setInfosysEmail] = useState("")
  const [eonEmail, setEonEmail] = useState("")
  const [centers, setCenters] = useState<Record<number, string>>({})

  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const [done, setDone] = useState("")

  const { data: wicCenters } = useQuery<WicCenter[]>({
    queryKey: ["kiosk-wic-centers"],
    queryFn: () => apiJson("/api/kiosk-tools/wic-centers"),
  })

  async function search(ev: FormEvent) {
    ev.preventDefault()
    if (!query.trim()) return
    setSearching(true); setError(""); setDone(""); setResults([]); setSelected(null)
    try {
      const data = await apiJson(`/api/kiosk-tools/agents/search?q=${encodeURIComponent(query.trim())}`)
      setResults(Array.isArray(data) ? data : [])
    } catch (e: any) {
      setError(e?.message ?? t("kioskTools.error"))
    } finally {
      setSearching(false)
    }
  }

  function select(agent: KioskAgentSearchResult) {
    setSelected(agent)
    setFirstName(agent.first_name ?? "")
    setLastName(agent.last_name ?? "")
    setTeamLead(agent.team_leader ?? "")
    setGroup(agent.agent_group ?? "")
    setEmployeeId(agent.employee_id ?? "")
    setEngagement(agent.engagement ?? "")
    setInfosysEmail(agent.infosys_email ?? "")
    setEonEmail(agent.eon_email ?? "")
    const map: Record<number, string> = {}
    for (const c of agent.wic_centers ?? []) map[c.id] = c.role || "BACKUP"
    setCenters(map)
    setDone(""); setError("")
  }

  function toggleCenter(id: number) {
    setCenters(prev => {
      const next = { ...prev }
      if (next[id]) delete next[id]
      else next[id] = "BACKUP"
      return next
    })
  }

  function setRole(id: number, role: string) {
    setCenters(prev => ({ ...prev, [id]: role }))
  }

  async function submit(ev: FormEvent) {
    ev.preventDefault()
    if (!selected) return
    setBusy(true); setError(""); setDone("")
    try {
      await apiJson(`/api/kiosk-tools/agent/${selected.id}`, {
        method: "PUT",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          firstName, lastName, teamLead, agentGroup: group,
          employeeId: employeeId || null, engagement: engagement || null,
          infosysEmail: infosysEmail || null, eonEmail: eonEmail || null,
          wicCenters: Object.entries(centers).map(([id, role]) => ({ wicCenterId: Number(id), role })),
        }),
      })
      setDone(t("kioskTools.agentUpdated"))
    } catch (e: any) {
      setError(e?.message ?? t("kioskTools.error"))
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="bg-raised border border-line-subtle" style={{ borderRadius: 10, padding: 20, display: "flex", flexDirection: "column", gap: 12 }}>
      <h2 className="text-ink" style={{ fontSize: 15, fontWeight: 600, margin: 0 }}>{t("kioskTools.editAgent")}</h2>

      <form onSubmit={search} style={{ display: "flex", gap: 8 }}>
        <input
          className="bg-sunken border border-line-subtle text-ink"
          style={{ ...fieldStyle, flex: 1 }}
          placeholder={t("kioskTools.searchAgentPlaceholder")}
          value={query}
          onChange={e => setQuery(e.target.value)}
        />
        <button type="submit" disabled={searching} style={{ padding: "7px 16px", borderRadius: 6, fontSize: 13, fontWeight: 600, border: "none", cursor: "pointer", background: "rgb(var(--action-solid))", color: "rgb(var(--action-fg))", opacity: searching ? 0.6 : 1 }}>
          {searching ? t("kioskTools.searching") : t("kioskTools.search")}
        </button>
      </form>

      {!selected && results.length > 0 && (
        <div style={{ display: "flex", flexDirection: "column", gap: 6 }}>
          {results.map(a => (
            <button key={a.id} type="button" onClick={() => select(a)}
              className="text-ink bg-sunken border border-line-subtle"
              style={{ textAlign: "left", padding: "8px 12px", borderRadius: 6, cursor: "pointer", fontSize: 13 }}>
              <span style={{ fontWeight: 600 }}>{a.full_name}</span>
              <span className="text-ink-soft" style={{ marginLeft: 8 }}>{a.employee_id ?? a.windows_username}</span>
              <span className="text-ink-muted" style={{ float: "right" }}>{a.agent_group ?? ""}</span>
            </button>
          ))}
        </div>
      )}
      {!selected && !searching && query.trim() && results.length === 0 && (
        <p className="text-ink-muted" style={{ fontSize: 12, margin: 0 }}>{t("kioskTools.noAgentsFound")}</p>
      )}

      {selected && (
        <form onSubmit={submit} style={{ display: "flex", flexDirection: "column", gap: 12 }}>
          <p className="text-ink-soft" style={{ fontSize: 12, margin: 0 }}>
            {t("kioskTools.windowsUsername")}: <span className="text-ink" style={{ fontWeight: 600 }}>{selected.windows_username}</span>
          </p>

          <div style={{ display: "grid", gridTemplateColumns: "1fr 1fr", gap: 12 }}>
            <div>
              <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.firstName")} *</label>
              <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={firstName} onChange={e => setFirstName(e.target.value)} />
            </div>
            <div>
              <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.lastName")} *</label>
              <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={lastName} onChange={e => setLastName(e.target.value)} />
            </div>
            <div>
              <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.teamLead")} *</label>
              <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={teamLead} onChange={e => setTeamLead(e.target.value)} />
            </div>
            <div>
              <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.group")} *</label>
              <select className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={group} onChange={e => setGroup(e.target.value)}>
                <option value="">{t("kioskTools.selectGroup")}</option>
                {GROUPS.map(g => <option key={g} value={g}>{g}</option>)}
              </select>
            </div>
            <div>
              <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.employeeId")}</label>
              <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={employeeId} onChange={e => setEmployeeId(e.target.value)} />
            </div>
            <div>
              <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.engagement")}</label>
              <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} placeholder="Full Time / Chat / SME" value={engagement} onChange={e => setEngagement(e.target.value)} />
            </div>
            <div>
              <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.infosysEmail")}</label>
              <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={infosysEmail} onChange={e => setInfosysEmail(e.target.value)} />
            </div>
            <div>
              <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.eonEmail")}</label>
              <input className="bg-sunken border border-line-subtle text-ink" style={fieldStyle} value={eonEmail} onChange={e => setEonEmail(e.target.value)} />
            </div>
          </div>

          <div>
            <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.wicCenters")}</label>
            <div style={{ display: "flex", flexDirection: "column", gap: 6 }}>
              {(wicCenters?.length ? wicCenters : []).map((c: WicCenter) => {
                const checked = centers[c.id] !== undefined
                return (
                  <div key={c.id} style={{ display: "flex", alignItems: "center", gap: 8, fontSize: 12 }}>
                    <label className="text-ink-soft" style={{ display: "flex", alignItems: "center", gap: 6, flex: 1, padding: "4px 10px", borderRadius: 6, background: "rgb(var(--surface-sunken))", cursor: "pointer" }}>
                      <input type="checkbox" checked={checked} onChange={() => toggleCenter(c.id)} />
                      <span>{c.city}{c.location ? ` — ${c.location}` : ""}</span>
                    </label>
                    {checked && (
                      <select
                        className="bg-sunken border border-line-subtle text-ink"
                        style={{ width: 130, padding: "5px 8px", borderRadius: 6, fontSize: 12, outline: "none" }}
                        value={centers[c.id]}
                        onChange={e => setRole(c.id, e.target.value)}>
                        {ROLES.map(r => <option key={r} value={r}>{r}</option>)}
                      </select>
                    )}
                  </div>
                )
              })}
            </div>
            {!wicCenters?.length && <span className="text-ink-muted" style={{ fontSize: 12 }}>{t("kioskTools.noWicCenters")}</span>}
          </div>

          {error && <p style={{ color: "rgb(var(--st-warn-fg))", fontSize: 12, margin: 0 }}>{error}</p>}
          {done && <p style={{ color: "rgb(var(--st-good-fg))", fontSize: 12, margin: 0 }}>{done}</p>}

          <div>
            <button type="submit" disabled={busy} style={{ padding: "8px 18px", borderRadius: 6, fontSize: 13, fontWeight: 600, border: "none", cursor: "pointer", background: "rgb(var(--action-solid))", color: "rgb(var(--action-fg))", opacity: busy ? 0.6 : 1 }}>
              {busy ? t("kioskTools.saving") : t("kioskTools.save")}
            </button>
          </div>
        </form>
      )}
    </div>
  )
}

function NewPackageCard() {
  const { t } = useTranslation()
  const [hostname, setHostname] = useState("")
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")

  async function submit(ev: FormEvent) {
    ev.preventDefault()
    setBusy(true); setError("")
    try {
      const res = await fetch("/api/kiosk-tools/package", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ hostname }),
      })
      if (!res.ok) {
        let msg = `API error ${res.status}`
        try { const b = await res.json(); if (b?.error) msg = b.error } catch { /* ignore */ }
        throw new Error(msg)
      }
      const blob = await res.blob()
      const url = URL.createObjectURL(blob)
      const a = document.createElement("a")
      a.href = url
      a.download = `${hostname.trim().toUpperCase()}.zip`
      a.click()
      URL.revokeObjectURL(url)
    } catch (e: any) {
      setError(e?.message ?? t("kioskTools.error"))
    } finally {
      setBusy(false)
    }
  }

  return (
    <form onSubmit={submit} className="bg-raised border border-line-subtle" style={{ borderRadius: 10, padding: 20, display: "flex", flexDirection: "column", gap: 12 }}>
      <h2 className="text-ink" style={{ fontSize: 15, fontWeight: 600, margin: 0 }}>{t("kioskTools.newPackage")}</h2>

      <div>
        <label className="text-ink-soft" style={labelStyle}>{t("kioskTools.computerName")} *</label>
        <input className="bg-sunken border border-line-subtle text-ink" style={{ ...fieldStyle, maxWidth: 360 }} value={hostname} onChange={e => setHostname(e.target.value)} />
      </div>

      <p className="text-ink-soft" style={{ fontSize: 12, margin: 0 }}>{t("kioskTools.packageNote")}</p>

      {error && <p style={{ color: "rgb(var(--st-warn-fg))", fontSize: 12, margin: 0 }}>{error}</p>}

      <div>
        <button type="submit" disabled={busy} style={{ padding: "8px 18px", borderRadius: 6, fontSize: 13, fontWeight: 600, border: "none", cursor: "pointer", background: "rgb(var(--action-solid))", color: "rgb(var(--action-fg))", opacity: busy ? 0.6 : 1 }}>
          {busy ? t("kioskTools.creating") : t("kioskTools.create")}
        </button>
      </div>
    </form>
  )
}

export default function KioskTools() {
  const { t } = useTranslation()
  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 20, maxWidth: 760 }}>
      <h1 className="text-ink" style={{ fontSize: 22, fontWeight: 600 }}>{t("kioskTools.title")}</h1>
      <NewAgentCard />
      <EditAgentCard />
      <NewPackageCard />
    </div>
  )
}
