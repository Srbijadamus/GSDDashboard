import { useQuery, useQueryClient } from "@tanstack/react-query"
import { useState, type FormEvent } from "react"
import { useTranslation } from "react-i18next"
import { api } from "../api/client"
import { useAuth } from "../auth/AuthContext"
import { NppBadge } from "../components/NppBadge"

type LocationForm = {
  displayName: string
  city: string
  fullAddress: string
  postalCode: string
  country: string
  bundesland: string
  minAgentsRequired: string
}

const emptyForm: LocationForm = {
  displayName: "", city: "", fullAddress: "", postalCode: "",
  country: "DE", bundesland: "", minAgentsRequired: "",
}

const inputCls = "bg-sunken border border-line-subtle text-ink"
const inputStyle: React.CSSProperties = {
  width: "100%", padding: "7px 12px", borderRadius: 6, fontSize: 13, outline: "none", boxSizing: "border-box",
}
const labelStyle: React.CSSProperties = {
  display: "block", fontSize: 11, fontWeight: 600, textTransform: "uppercase",
  letterSpacing: ".05em", marginBottom: 4,
}

export default function WicLocations() {
  const { t } = useTranslation()
  const { session } = useAuth()
  const queryClient = useQueryClient()
  const canEdit = session?.role === "DEV" || session?.role === "RTM"

  const [country, setCountry] = useState("")
  const [search, setSearch] = useState("")

  const [modal, setModal] = useState<null | { mode: "add" } | { mode: "edit"; loc: any }>(null)
  const [form, setForm] = useState<LocationForm>(emptyForm)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")

  const { data, isLoading } = useQuery({
    queryKey: ["wic-locations"],
    queryFn: api.wic.locations
  })

  const filtered = data?.filter((l: any) =>
    (!country || l.country === country) &&
    (!search || l.displayName?.toLowerCase().includes(search.toLowerCase()) ||
     l.city?.toLowerCase().includes(search.toLowerCase()))
  ) ?? []

  function openAdd() {
    setForm(emptyForm)
    setError("")
    setModal({ mode: "add" })
  }

  function openEdit(loc: any) {
    setForm({
      displayName: loc.displayName ?? "",
      city: loc.city ?? "",
      fullAddress: loc.fullAddress ?? "",
      postalCode: loc.postalCode ?? "",
      country: loc.country ?? "DE",
      bundesland: loc.bundesland ?? "",
      minAgentsRequired: loc.minAgentsRequired != null ? String(loc.minAgentsRequired) : "",
    })
    setError("")
    setModal({ mode: "edit", loc })
  }

  async function submit(ev: FormEvent) {
    ev.preventDefault()
    setBusy(true); setError("")
    try {
      const body = {
        displayName: form.displayName,
        city: form.city || null,
        fullAddress: form.fullAddress || null,
        postalCode: form.postalCode || null,
        country: form.country,
        bundesland: form.bundesland || null,
        minAgentsRequired: form.minAgentsRequired ? Number(form.minAgentsRequired) : null,
      }
      if (modal?.mode === "edit") {
        await api.wic.updateLocation((modal as any).loc.id, body)
      } else {
        await api.wic.createLocation(body)
      }
      setModal(null)
      queryClient.invalidateQueries({ queryKey: ["wic-locations"] })
    } catch (e: any) {
      setError(e?.message ?? t("wicLocations.error"))
    } finally {
      setBusy(false)
    }
  }

  async function deactivate(loc: any) {
    if (!window.confirm(t("wicLocations.deactivateConfirm"))) return
    try {
      await api.wic.deactivateLocation(loc.id)
      queryClient.invalidateQueries({ queryKey: ["wic-locations"] })
    } catch (e: any) {
      window.alert(e?.message ?? t("wicLocations.error"))
    }
  }

  const isEdit = modal?.mode === "edit"

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 16 }}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
        <h1 className="text-ink" style={{ fontSize: 22, fontWeight: 600 }}>{t("nav.wicLocations")}</h1>
        {canEdit && (
          <button onClick={openAdd}
            style={{ padding: "8px 16px", borderRadius: 6, fontSize: 13, fontWeight: 600, border: "none", cursor: "pointer", background: "rgb(var(--action-solid))", color: "rgb(var(--action-fg))" }}>
            {t("wicLocations.add")}
          </button>
        )}
      </div>

      <div style={{ display: "grid", gridTemplateColumns: "repeat(3, 1fr)", gap: 12 }}>
        {[
          { label: "Total", value: data?.length ?? 0,                                         color: "rgb(var(--st-info-fg))" },
          { label: "DE",    value: data?.filter((l: any) => l.country === "DE").length ?? 0,  color: "rgb(var(--text-primary))" },
          { label: "NL",    value: data?.filter((l: any) => l.country === "NL").length ?? 0,  color: "rgb(var(--st-warn-fg))" },
        ].map(s => (
          <div key={s.label} className="bg-raised border border-line-subtle" style={{ borderRadius: 8, padding: "16px 20px" }}>
            <div className="text-ink-soft" style={{ fontSize: 10, textTransform: "uppercase", letterSpacing: ".08em", marginBottom: 6 }}>{s.label}</div>
            <div className="font-mono" style={{ fontSize: 28, fontWeight: 600, color: s.color }}>{s.value}</div>
          </div>
        ))}
      </div>

      <div style={{ display: "flex", gap: 10 }}>
        <input placeholder="Search location or city..." value={search} onChange={e => setSearch(e.target.value)}
          className="bg-raised border border-line-subtle text-ink"
          style={{ flex: 1, padding: "7px 12px", borderRadius: 6, fontSize: 12, outline: "none" }} />
        <select value={country} onChange={e => setCountry(e.target.value)}
          className="bg-raised border border-line-subtle text-ink-muted"
          style={{ padding: "7px 12px", borderRadius: 6, fontSize: 12 }}>
          <option value="">All Countries</option>
          <option value="DE">DE</option>
          <option value="NL">NL</option>
        </select>
      </div>

      <div className="bg-raised border border-line-subtle" style={{ borderRadius: 8, overflow: "hidden" }}>
        <table style={{ width: "100%", borderCollapse: "collapse", fontSize: 12 }}>
          <thead>
            <tr className="bg-sunken">
              {["Location", "City", "Country", "Address", "Opening Schedule", "Status", canEdit ? "Actions" : ""].filter(Boolean).map(h => (
                <th key={h} className="text-ink-soft border-b border-line-subtle" style={{ padding: "10px 12px", textAlign: "left", fontSize: 10,
                  fontWeight: 500, textTransform: "uppercase", letterSpacing: ".07em" }}>{h}</th>
              ))}
            </tr>
          </thead>
          <tbody>
            {isLoading && Array.from({length: 5}).map((_, i) => (
              <tr key={`sk-${i}`} className="border-b border-line-subtle">
                {Array.from({length: canEdit ? 7 : 6}).map((_, j) => (
                  <td key={j} style={{ padding: "10px 12px" }}><div className="skeleton" style={{ height: 11 }} /></td>
                ))}
              </tr>
            ))}
            {!isLoading && filtered.length === 0 && (
              <tr><td colSpan={canEdit ? 7 : 6} className="text-ink-soft" style={{ padding: 24, textAlign: "center" }}>No locations found</td></tr>
            )}
            {filtered.map((l: any) => (
              <tr key={l.id} className="border-b border-line-subtle transition-colors hover:bg-hovered">
                <td style={{ padding: "9px 12px", fontWeight: 500, display: "flex", alignItems: "center", gap: 5 }}>
                  {l.displayName}
                  {l.isNpp && <NppBadge />}
                </td>
                <td className="text-ink-muted" style={{ padding: "9px 12px" }}>{l.city}</td>
                <td style={{ padding: "9px 12px" }}>
                  <span className={`font-mono ${l.country === "NL" ? "bg-warn-bg text-warn-fg" : "bg-info-bg text-info-fg"}`}
                    style={{ padding: "2px 7px", borderRadius: 4, fontSize: 10 }}>{l.country}</span>
                </td>
                <td className="text-ink-soft" style={{ padding: "9px 12px", fontSize: 11 }}>{l.fullAddress}</td>
                <td className="text-ink-muted" style={{ padding: "9px 12px", fontSize: 11 }}>{l.openingSchedule || "—"}</td>
                <td style={{ padding: "9px 12px" }}>
                  <span className="font-mono bg-good-bg text-good-fg"
                    style={{ padding: "2px 7px", borderRadius: 4, fontSize: 10 }}>Active</span>
                </td>
                {canEdit && (
                  <td style={{ padding: "9px 12px", whiteSpace: "nowrap" }}>
                    <button onClick={() => openEdit(l)} className="text-ink-soft"
                      style={{ padding: "4px 8px", borderRadius: 4, fontSize: 11, fontWeight: 600, border: "1px solid rgb(var(--border-default))", cursor: "pointer", background: "transparent", marginRight: 6 }}>
                      {t("wicLocations.edit")}
                    </button>
                    <button onClick={() => deactivate(l)}
                      style={{ padding: "4px 8px", borderRadius: 4, fontSize: 11, fontWeight: 600, border: "1px solid rgb(var(--st-crit-bd) / .5)", cursor: "pointer", background: "transparent", color: "rgb(var(--st-crit-fg))" }}>
                      {t("wicLocations.deactivate")}
                    </button>
                  </td>
                )}
              </tr>
            ))}
          </tbody>
        </table>
        <div className="border-t border-line-subtle text-ink-soft font-mono" style={{ padding: "8px 12px", fontSize: 11 }}>
          {filtered.length} locations
        </div>
      </div>

      {modal && (
        <div role="dialog" aria-modal="true" style={{ position: "fixed", inset: 0, background: "rgb(var(--surface-scrim) / .5)", display: "grid", placeItems: "center", zIndex: 100, padding: 16 }}>
          <div style={{ background: "rgb(var(--surface-overlay))", border: "1px solid rgb(var(--border-default))", borderRadius: 12, padding: 20, maxWidth: 540, width: "100%", maxHeight: "90vh", overflow: "auto" }}>
            <h3 className="text-ink" style={{ fontSize: 16, fontWeight: 600, margin: "0 0 14px" }}>
              {isEdit ? t("wicLocations.editTitle") : t("wicLocations.addTitle")}
            </h3>
            <form onSubmit={submit} style={{ display: "flex", flexDirection: "column", gap: 12 }}>
              <div style={{ display: "grid", gridTemplateColumns: "1fr 1fr", gap: 12 }}>
                <div>
                  <label className="text-ink-soft" style={labelStyle}>{t("wicLocations.displayName")} *</label>
                  <input className={inputCls} style={inputStyle} value={form.displayName} onChange={e => setForm({ ...form, displayName: e.target.value })} required />
                </div>
                <div>
                  <label className="text-ink-soft" style={labelStyle}>{t("wicLocations.city")}</label>
                  <input className={inputCls} style={inputStyle} value={form.city} onChange={e => setForm({ ...form, city: e.target.value })} />
                </div>
                <div>
                  <label className="text-ink-soft" style={labelStyle}>{t("wicLocations.address")} *</label>
                  <input className={inputCls} style={inputStyle} value={form.fullAddress} onChange={e => setForm({ ...form, fullAddress: e.target.value })} required />
                </div>
                <div>
                  <label className="text-ink-soft" style={labelStyle}>{t("wicLocations.postalCode")}</label>
                  <input className={inputCls} style={inputStyle} value={form.postalCode} onChange={e => setForm({ ...form, postalCode: e.target.value })} />
                </div>
                <div>
                  <label className="text-ink-soft" style={labelStyle}>{t("wicLocations.country")}</label>
                  <select className={inputCls} style={inputStyle} value={form.country} onChange={e => setForm({ ...form, country: e.target.value })}>
                    <option value="DE">DE</option>
                    <option value="NL">NL</option>
                  </select>
                </div>
                <div>
                  <label className="text-ink-soft" style={labelStyle}>{t("wicLocations.bundesland")}</label>
                  <input className={inputCls} style={inputStyle} value={form.bundesland} onChange={e => setForm({ ...form, bundesland: e.target.value })} />
                </div>
                <div>
                  <label className="text-ink-soft" style={labelStyle}>{t("wicLocations.minAgents")}</label>
                  <input className={inputCls} style={inputStyle} type="number" min={0} value={form.minAgentsRequired} onChange={e => setForm({ ...form, minAgentsRequired: e.target.value })} />
                </div>
                {isEdit && (
                  <div>
                    <label className="text-ink-soft" style={labelStyle}>{t("wicLocations.locationCode")}</label>
                    <input className="bg-sunken border border-line-subtle text-ink-muted font-mono" style={{ ...inputStyle, fontSize: 11 }} value={(modal as any).loc.locationCode} disabled />
                  </div>
                )}
              </div>

              {error && <p style={{ color: "rgb(var(--st-warn-fg))", fontSize: 12, margin: 0 }}>{error}</p>}

              <div style={{ display: "flex", justifyContent: "flex-end", gap: 8 }}>
                <button type="button" onClick={() => setModal(null)}
                  style={{ padding: "7px 14px", borderRadius: 6, fontSize: 13, fontWeight: 600, border: "1px solid rgb(var(--border-default))", cursor: "pointer", background: "transparent", color: "rgb(var(--text-secondary))" }}>
                  {t("wicLocations.cancel")}
                </button>
                <button type="submit" disabled={busy}
                  style={{ padding: "7px 14px", borderRadius: 6, fontSize: 13, fontWeight: 600, border: "none", cursor: "pointer", background: "rgb(var(--action-solid))", color: "rgb(var(--action-fg))", opacity: busy ? 0.6 : 1 }}>
                  {busy ? t("wicLocations.saving") : t("wicLocations.save")}
                </button>
              </div>
            </form>
          </div>
        </div>
      )}
    </div>
  )
}
