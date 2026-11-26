import { BrowserRouter, Routes, Route, Navigate } from "react-router-dom"
import { AuthProvider } from "./auth/AuthContext"
import { RequireAuth } from "./auth/RequireAuth"
import Login from "./pages/Login"
import AgentHome from "./pages/AgentHome"
import { AppShell } from "./layout/AppShell"
import Overview from "./pages/Overview"
import { OverviewErrorBoundary } from "./components/OverviewErrorBoundary"
import Employees from "./pages/Employees"
import SickLeave from "./pages/SickLeave"
import Vacations from "./pages/Vacations"
import WicLocations from "./pages/WicLocations"
import WicShifts from "./pages/WICShifts/index"
import Pipeline from "./pages/Pipeline"
import Rollout from "./pages/Rollout"
import Training from "./pages/Training"
import WicAttendance from "./pages/WicAttendance"
import RemoteAttendance from "./pages/RemoteAttendance"
import WicSchedule from "./pages/WicSchedule"
import Shifts from "./pages/Shifts"
import Roster from "./pages/Roster"
import ALBalance from "./pages/ALBalance"
import Attendance from "./pages/Attendance"
import ALCalendar from "./pages/ALCalendar"
import VWICPage from "./pages/VWICPage"
import BreakPlanner from "./pages/BreakPlanner"
import WicCoverage from "./pages/WicCoverage"
import BoList from "./pages/BoList"
import WicAnnualLeave from "./pages/WicAnnualLeave"
import BulkRtm from "./pages/BulkRtm"
import WicAssistant from "./pages/WicAssistant"
import Export from "./pages/Export"
import RtmReports from "./pages/RtmReports"
import KioskTools from "./pages/KioskTools"

export default function App() {
  return (
    <BrowserRouter>
      <AuthProvider>
      <Routes>
        <Route path="/login" element={<Login />} />
        <Route element={<RequireAuth><AppShell /></RequireAuth>}>
          <Route index element={<OverviewErrorBoundary><Overview /></OverviewErrorBoundary>} />
          <Route path="/my"             element={<AgentHome />} />
          <Route path="/shifts"          element={<Shifts />} />
          <Route path="/roster"          element={<Roster />} />
          <Route path="/wic-shifts"      element={<WicShifts />} />
          <Route path="/vwic"            element={<VWICPage />} />
          <Route path="/breaks"          element={<BreakPlanner />} />
          <Route path="/wic-attendance"  element={<OverviewErrorBoundary><WicAttendance /></OverviewErrorBoundary>} />
          <Route path="/remote-attendance" element={<OverviewErrorBoundary><RemoteAttendance /></OverviewErrorBoundary>} />
          <Route path="/wic-schedule"    element={<WicSchedule />} />
          <Route path="/pipeline"        element={<Pipeline />} />
          <Route path="/rollout"         element={<Rollout />} />
          <Route path="/training"        element={<Training />} />
          <Route path="/wic"             element={<WicLocations />} />
          <Route path="/attendance"      element={<Attendance />} />
          <Route path="/sickleave"       element={<SickLeave />} />
          <Route path="/vacations"       element={<Vacations />} />
          <Route path="/albalance"       element={<ALBalance />} />
          <Route path="/alcalendar"      element={<ALCalendar />} />
          <Route path="/employees"       element={<Employees />} />
          <Route path="/wic-coverage"    element={<WicCoverage />} />
          <Route path="/wic-al"          element={<WicAnnualLeave />} />
          <Route path="/assistant"       element={<WicAssistant />} />
          <Route path="/wic-assistant"   element={<Navigate to="/assistant" replace />} />
          <Route path="/bo-list"         element={<BoList />} />
          <Route path="/bulk-rtm"        element={<BulkRtm />} />
          <Route path="/export"          element={<Export />} />
          <Route path="/rtm-reports"     element={<RtmReports />} />
          <Route path="/kiosk-tools"     element={<KioskTools />} />
        </Route>
      </Routes>
      </AuthProvider>
    </BrowserRouter>
  )
}
