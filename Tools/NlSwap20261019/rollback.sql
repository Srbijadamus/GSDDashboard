-- ROLLBACK for NL swap data fix (2026-10-19) — Ivan 9074512.
-- Reverses the one-transaction fix below to the exact before-state.
-- Run with: sqlcmd -S localhost\SQLEXPRESS -E -C -d GSDDashboard -i rollback.sql
BEGIN TRANSACTION;

-- 1. Restore the deactivated MAIN Zwolle assignment (Id 185).
UPDATE WicAgentAssignments SET IsActive = 1 WHERE Id = 185;

-- 2. Restore ShiftEntries: AgentTask back to Zwolle, SourceModule back to Roster.
UPDATE ShiftEntries
SET AgentTask = 'Zwolle', SourceModule = 'Roster'
WHERE Id IN (71279, 71281, 71284, 71286, 71289, 71291, 71294, 71296)
  AND EmployeeId = '9074512';

-- 3. Restore on-site WicShiftEntries back to Zwolle.
UPDATE WicShiftEntries
SET SupportLocation = 'Zwolle',
    LocationCode    = 'NL~8041 BL~Zwolle~Grote Voort 247',
    WorkingShift    = '08:00-17:00'
WHERE Id IN (67240, 67241, 67242, 67243, 67244, 67245, 67246, 67247)
  AND EmployeeId = '9074512';

COMMIT;
