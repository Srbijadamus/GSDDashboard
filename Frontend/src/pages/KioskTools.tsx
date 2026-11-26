import { useState } from "react"
import type { CSSProperties, FormEvent } from "react"
import { useTranslation } from "react-i18next"
import { useQuery } from "@tanstack/react-query"

const GROUPS = ["WIC", "VOICE", "VWIC", "BO"]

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
      <NewPackageCard />
    </div>
  )
}
