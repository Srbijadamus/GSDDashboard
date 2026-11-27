-- NL swap data fix (2026-10-19) — Ivan 9074512, whole November to Den Bosch.
-- No names in the report; S60028 is NOT written. One transaction.
SET XACT_ABORT ON;
BEGIN TRANSACTION;

-- 1. Deactivate the MAIN Zwolle assignment (row NOT deleted). MAIN s-Hertogenbosch stays active.
UPDATE WicAgentAssignments SET IsActive = 0 WHERE Id = 185;

-- 2. ShiftEntries: every auto (ManualChangeBy IS NULL) WIC_DUTY day still on Zwolle
--    -> Den Bosch, marker SourceModule.
UPDATE ShiftEntries
SET AgentTask    = 's-Hertogenbosch',
    SourceModule = 'SHIFT_FIX 2026-10-19 NL_SWAP'
WHERE EmployeeId = '9074512'
  AND ShiftType  = 'WIC_DUTY'
  AND AgentTask  = 'Zwolle'
  AND ManualChangeBy IS NULL
  AND ShiftDate >= '2026-11-01' AND ShiftDate <= '2026-11-30';

-- 3. On-site WicShiftEntries for the same days: SupportLocation Zwolle -> s-Hertogenbosch.
--    WorkingShift = shift (08:00-17:00) ∩ Den Bosch opening hours (08:00-17:00) = 08:00-17:00.
UPDATE WicShiftEntries
SET SupportLocation = 's-Hertogenbosch',
    LocationCode    = 'NL~5211 AK~s-Hertogenbosch~Willemsplein 4',
    WorkingShift    = '08:00-17:00'
WHERE EmployeeId = '9074512'
  AND SupportLocation = 'Zwolle'
  AND IsOnSite = 1
  AND ShiftDate IN ('2026-11-02','2026-11-04','2026-11-09','2026-11-11','2026-11-16','2026-11-18','2026-11-23','2026-11-25');

COMMIT;
