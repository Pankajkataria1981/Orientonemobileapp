-- orient:reapply-on-change
-- =====================================================================================================
-- 0025_EnterpriseSeed.sql  —  Reference data for the enterprise modules. NO employees, NO passwords, NO secrets,
-- NO transactional data, NO leave balances.
--   1. Permission registry: new codes + metadata (DisplayName/Module/ActionName/IsSensitive/IsMobileFeature/SortOrder)
--      for all codes (§1). Metadata is refreshed on every apply; Category/Description of pre-existing codes stay as 0015 set them.
--   2. Default role grants (§1.1) — applied ONLY for permission codes inserted by this run, so a grant an administrator
--      removed later is never re-added when this script is re-applied.
--   3. Settings (§7) — inserted when missing; metadata refreshed; values never overwritten. Settings version bumped
--      when keys were added (clients re-download).
--   4. Leave types, purposes, neutral policies (no limits; HR configures), broadcast categories.
-- Idempotent. Codes/keys must match Orient.Domain (Permissions / PermissionRegistry / SettingKeys).
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- ------------------------------------------------------------------ 1 + 2. Permissions and default role grants
DECLARE @P TABLE (PermissionCode VARCHAR(64) PRIMARY KEY, DisplayName VARCHAR(64), Module NVARCHAR(50), ActionName VARCHAR(20),
                  IsSensitive BIT, IsMobileFeature BIT, SortOrder INT, Description NVARCHAR(300));
INSERT @P VALUES
 -- Verbatim from Orient.Domain.PermissionRegistry.All (src/Orient.Domain/AccessControl.cs). Keep in sync.
 ('mobile.use',            'App.MobileUse',              N'App',            'View',       0, 1,  100, N'Use the mobile app (login gate)'),
 ('attendance.mark',       'Attendance.Mark',            N'Attendance',     'Submit',     0, 1,  200, N'Mark own attendance'),
 ('attendance.history',    'Attendance.History',         N'Attendance',     'View',       0, 1,  210, N'View own attendance history'),
 ('attendance.view',       'Attendance.View',            N'Attendance',     'View',       0, 0,  220, N'View attendance of others (data scope)'),
 ('attendance.verify',     'Attendance.Approve',         N'Attendance',     'Approve',    0, 0,  230, N'Verify / reject flagged attendance'),
 ('attendance.correct',    'Attendance.Admin',           N'Attendance',     'Administer', 0, 0,  240, N'Approve attendance corrections'),
 ('duty.start',            'Duty.Start',                 N'Duty',           'Submit',     0, 1,  300, N'Start duty (tracking session)'),
 ('duty.end',              'Duty.End',                   N'Duty',           'Submit',     0, 1,  310, N'End duty'),
 ('duty.history',          'Duty.ViewHistory',           N'Duty',           'View',       0, 1,  320, N'View own duty history'),
 ('tracking.own',          'Tracking.OwnRoute',          N'Tracking',       'View',       0, 1,  400, N'View own route'),
 ('tracking.view.live',    'Tracking.ViewTeam',          N'Tracking',       'View',       1, 1,  410, N'View live locations (data scope)'),
 ('tracking.view.history', 'Tracking.ViewTeamHistory',   N'Tracking',       'View',       1, 1,  420, N'View route history / playback (data scope)'),
 ('tracking.view.all',     'Tracking.ViewAll',           N'Tracking',       'View',       1, 0,  430, N'View tracking of all employees (ignores data scope, tracking only)'),
 ('tracking.settings',     'Tracking.Settings',          N'Tracking',       'Configure',  0, 0,  440, N'Change tracking settings'),
 ('visit.own',             'Visit.View',                 N'Visit',          'View',       0, 1,  500, N'View own visits'),
 ('visit.create',          'Visit.Create',               N'Visit',          'Create',     0, 1,  510, N'Create visits'),
 ('visit.checkin',         'Visit.CheckIn',              N'Visit',          'Submit',     0, 1,  520, N'Check in to a visit / add activities'),
 ('visit.checkout',        'Visit.CheckOut',             N'Visit',          'Submit',     0, 1,  530, N'Check out of a visit'),
 ('visit.plan',            'Visit.Plan',                 N'Visit',          'Create',     0, 0,  540, N'Plan / assign visits'),
 ('visit.approve',         'Visit.Approve',              N'Visit',          'Approve',    0, 0,  550, N'Approve / reject visits'),
 ('visit.view',            'Visit.ViewTeam',             N'Visit',          'View',       0, 0,  560, N'View visits of others (data scope)'),
 ('visit.admin',           'Visit.Admin',                N'Visit',          'Administer', 0, 0,  570, N'Maintain visit masters'),
 ('fuel.own',              'Fuel.View',                  N'Fuel',           'View',       0, 1,  600, N'View own fuel history'),
 ('fuel.create',           'Fuel.Create',                N'Fuel',           'Create',     0, 1,  610, N'Create fuel entries'),
 ('fuel.view',             'Fuel.ViewTeam',              N'Fuel',           'View',       0, 0,  620, N'View fuel transactions of others (data scope)'),
 ('fuel.verify',           'Fuel.Verify',                N'Fuel',           'Approve',    0, 0,  630, N'Verify / reject fuel transactions, resolve fuel alerts'),
 ('fuel.approve',          'Fuel.Approve',               N'Fuel',           'Approve',    0, 0,  640, N'Approve fuel transactions'),
 ('fuel.admin',            'Fuel.Admin',                 N'Fuel',           'Administer', 0, 0,  650, N'Maintain fuel stations and fuel masters'),
 ('vehicle.manage',        'Vehicles.Manage',            N'Fuel',           'Administer', 0, 0,  660, N'Maintain vehicles, assignments and fuel stations'),
 ('leave.apply',           'Leave.Apply',                N'Leave',          'Submit',     0, 1,  700, N'Apply for leave'),
 ('leave.own',             'Leave.ViewOwn',              N'Leave',          'View',       0, 1,  710, N'View own leave requests and balance'),
 ('leave.withdraw',        'Leave.Withdraw',             N'Leave',          'Edit',       0, 1,  720, N'Withdraw own leave requests'),
 ('leave.approve.team',    'Leave.ApproveTeam',          N'Leave',          'Approve',    0, 1,  730, N'Approve / reject leave of the team'),
 ('leave.view.team',       'Leave.ViewTeam',             N'Leave',          'View',       0, 1,  740, N'View team leave'),
 ('leave.admin',           'Leave.Admin',                N'Leave',          'Administer', 1, 0,  750, N'HR override, leave masters, balances, holidays, eligibility'),
 ('salaryslip.own',        'SalarySlip.ViewOwn',         N'SalarySlip',     'View',       1, 1,  800, N'View own salary slips'),
 ('salaryslip.download',   'SalarySlip.DownloadOwn',     N'SalarySlip',     'Download',   1, 1,  810, N'Download own salary slips'),
 ('salaryslip.upload',     'SalarySlip.Upload',          N'SalarySlip',     'Create',     1, 0,  820, N'Upload salary slips'),
 ('salaryslip.import',     'SalarySlip.Import',          N'SalarySlip',     'Create',     1, 0,  830, N'Bulk import salary slips'),
 ('salaryslip.admin',      'SalarySlip.Admin',           N'SalarySlip',     'Administer', 1, 0,  840, N'Card number mapping, slip administration, access audit'),
 ('broadcast.view',        'Broadcast.View',             N'Broadcast',      'View',       0, 1,  900, N'Broadcast inbox'),
 ('broadcast.create.team', 'Broadcast.CreateTeam',       N'Broadcast',      'Create',     0, 1,  910, N'Send broadcasts to the own team'),
 ('broadcast.create.dept', 'Broadcast.CreateDepartment', N'Broadcast',      'Create',     0, 1,  920, N'Send broadcasts to own / assigned departments and units'),
 ('broadcast.create.all',  'Broadcast.CreateAll',        N'Broadcast',      'Create',     0, 1,  930, N'Send broadcasts to everyone'),
 ('broadcast.schedule',    'Broadcast.Schedule',         N'Broadcast',      'Create',     0, 1,  940, N'Schedule broadcasts'),
 ('broadcast.reports',     'Broadcast.ViewReports',      N'Broadcast',      'View',       0, 1,  950, N'Broadcast delivery / read / acknowledgment reports'),
 ('broadcast.admin',       'Broadcast.Admin',            N'Broadcast',      'Administer', 0, 0,  960, N'Broadcast categories, all broadcasts, delete'),
 ('alert.view',            'Alerts.View',                N'Alerts',         'View',       0, 0, 1000, N'View alerts'),
 ('alert.manage',          'Alerts.Manage',              N'Alerts',         'Edit',       0, 0, 1010, N'Acknowledge / resolve alerts'),
 ('employee.view',         'Users.View',                 N'Users',          'View',       0, 0, 1100, N'View employees'),
 ('employee.create',       'Users.Create',               N'Users',          'Create',     0, 0, 1110, N'Create employees'),
 ('employee.manage',       'Users.Edit',                 N'Users',          'Edit',       0, 0, 1120, N'Edit / deactivate employees, reset passwords'),
 ('access.manage',         'Users.AssignPermissions',    N'Users',          'Administer', 1, 0, 1130, N'Assign roles, permission overrides and data scope to users'),
 ('role.manage',           'Roles.Manage',               N'Users',          'Administer', 1, 0, 1140, N'Manage roles and permissions'),
 ('device.manage',         'Devices.Manage',             N'Users',          'Administer', 0, 0, 1150, N'Approve / revoke devices'),
 ('settings.manage',       'Settings.Manage',            N'Administration', 'Configure',  1, 0, 1200, N'Change system settings'),
 ('company.manage',        'Company.Manage',             N'Administration', 'Configure',  0, 0, 1210, N'Edit company profile and logo'),
 ('app.release.manage',    'AppRelease.Manage',          N'Administration', 'Administer', 0, 0, 1220, N'Upload / publish mobile app releases'),
 ('evidence.view',         'Evidence.View',              N'Administration', 'View',       0, 0, 1230, N'View evidence photos / documents'),
 ('report.view',           'Reports.View',               N'Reports',        'View',       0, 0, 1300, N'View reports and dashboard'),
 ('report.export',         'Reports.Export',             N'Reports',        'Export',     0, 0, 1310, N'Export reports (Excel / PDF / CSV)'),
 ('audit.view',            'Audit.View',                 N'Security',       'View',       1, 0, 1400, N'View the audit log and verify the hash chain'),
 ('security.alerts',       'Security.ViewAlerts',        N'Security',       'View',       1, 0, 1410, N'Security dashboard and security alerts');

DECLARE @New TABLE (PermissionCode VARCHAR(64) PRIMARY KEY);

INSERT dbo.AppPermission (PermissionCode, Category, Description, DisplayName, Module, ActionName, IsSensitive, IsMobileFeature, SortOrder)
OUTPUT inserted.PermissionCode INTO @New (PermissionCode)
SELECT p.PermissionCode, p.Module, p.Description, p.DisplayName, p.Module, p.ActionName, p.IsSensitive, p.IsMobileFeature, p.SortOrder
FROM @P AS p
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppPermission AS x WHERE x.PermissionCode = p.PermissionCode);

UPDATE x SET x.DisplayName = p.DisplayName, x.Module = p.Module, x.ActionName = p.ActionName,
             x.IsSensitive = p.IsSensitive, x.IsMobileFeature = p.IsMobileFeature, x.SortOrder = p.SortOrder
FROM dbo.AppPermission AS x JOIN @P AS p ON p.PermissionCode = x.PermissionCode;

-- Default grants for the codes inserted just now (§1.1)
DECLARE @Map TABLE (RoleName NVARCHAR(50), PermissionCode VARCHAR(64), PRIMARY KEY (RoleName, PermissionCode));
DECLARE @SelfService TABLE (PermissionCode VARCHAR(64) PRIMARY KEY);
INSERT @SelfService VALUES ('attendance.mark'), ('attendance.history'), ('duty.start'), ('duty.end'), ('duty.history'), ('tracking.own'),
    ('visit.own'), ('visit.create'), ('visit.checkin'), ('visit.checkout'), ('fuel.own'), ('fuel.create'), ('leave.apply'), ('leave.own'),
    ('leave.withdraw'), ('salaryslip.own'), ('salaryslip.download'), ('broadcast.view');

-- every role that holds mobile.use gets the self-service set
INSERT @Map (RoleName, PermissionCode)
SELECT DISTINCT r.RoleName, s.PermissionCode
FROM dbo.AppRole AS r
JOIN dbo.AppRolePermission AS rp ON rp.RoleID = r.RoleID
JOIN dbo.AppPermission AS mu ON mu.PermissionID = rp.PermissionID AND mu.PermissionCode = 'mobile.use'
CROSS JOIN @SelfService AS s;

-- SuperAdmin: every code; Admin: every code except role.manage (access.manage included; H-01 rules enforced by the application)
INSERT @Map (RoleName, PermissionCode)
SELECT N'SuperAdmin', p.PermissionCode FROM @P AS p
WHERE NOT EXISTS (SELECT 1 FROM @Map AS m WHERE m.RoleName = N'SuperAdmin' AND m.PermissionCode = p.PermissionCode);
INSERT @Map (RoleName, PermissionCode)
SELECT N'Admin', p.PermissionCode FROM @P AS p
WHERE p.PermissionCode <> 'role.manage'
  AND NOT EXISTS (SELECT 1 FROM @Map AS m WHERE m.RoleName = N'Admin' AND m.PermissionCode = p.PermissionCode);

DECLARE @Extra TABLE (RoleName NVARCHAR(50), PermissionCode VARCHAR(64), PRIMARY KEY (RoleName, PermissionCode));
INSERT @Extra VALUES
 (N'Supervisor', 'leave.approve.team'), (N'Supervisor', 'leave.view.team'), (N'Supervisor', 'broadcast.create.team'), (N'Supervisor', 'broadcast.reports'),
 (N'HRManager', 'leave.approve.team'), (N'HRManager', 'leave.view.team'), (N'HRManager', 'leave.admin'), (N'HRManager', 'salaryslip.upload'),
 (N'HRManager', 'salaryslip.import'), (N'HRManager', 'salaryslip.admin'), (N'HRManager', 'broadcast.create.dept'), (N'HRManager', 'broadcast.create.all'),
 (N'HRManager', 'broadcast.schedule'), (N'HRManager', 'broadcast.reports'), (N'HRManager', 'employee.create'),
 (N'FleetManager', 'fuel.approve'), (N'FleetManager', 'fuel.admin'),
 (N'Auditor', 'audit.view'), (N'Auditor', 'security.alerts'), (N'Auditor', 'broadcast.reports');
INSERT @Map (RoleName, PermissionCode)
SELECT e.RoleName, e.PermissionCode FROM @Extra AS e
WHERE NOT EXISTS (SELECT 1 FROM @Map AS m WHERE m.RoleName = e.RoleName AND m.PermissionCode = e.PermissionCode);

INSERT dbo.AppRolePermission (RoleID, PermissionID)
SELECT r.RoleID, p.PermissionID
FROM @Map AS m
JOIN @New AS n ON n.PermissionCode = m.PermissionCode           -- only codes created by this run
JOIN dbo.AppRole AS r ON r.RoleName = m.RoleName
JOIN dbo.AppPermission AS p ON p.PermissionCode = m.PermissionCode
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppRolePermission AS x WHERE x.RoleID = r.RoleID AND x.PermissionID = p.PermissionID);

-- Holders of roles whose permissions changed must re-download their access snapshot.
UPDATE c SET c.AccessVersion = c.AccessVersion + 1, c.UpdatedUtc = SYSUTCDATETIME()
FROM dbo.AppUserCredential AS c
WHERE EXISTS (SELECT 1 FROM @New) AND c.AccessVersion < 2147483646;
GO

-- ------------------------------------------------------------------ 3. Settings (§7)
DECLARE @S TABLE (SettingKey VARCHAR(100) PRIMARY KEY, DefaultValue NVARCHAR(1000), DataType VARCHAR(10), Category VARCHAR(30),
                  MinValue DECIMAL(18,4) NULL, MaxValue DECIMAL(18,4) NULL, IsEmployeeVisible BIT, Description NVARCHAR(500));
INSERT @S VALUES
 -- Leave
 ('ShortLeaveMaximumHours',         N'2',           'int',    'Leave', 1, 8, 1, N'Maximum duration of a short leave (hours)'),
 ('ShortLeaveMaxPerMonth',          N'2',           'int',    'Leave', 0, 31, 1, N'Maximum short leaves per calendar month'),
 ('AllowBackdatedShortLeave',       N'false',       'bool',   'Leave', NULL, NULL, 1, N'Allow short leave for a past date'),
 ('ShortLeaveMinAdvanceMinutes',    N'0',           'int',    'Leave', 0, 1440, 1, N'Minimum minutes in advance a short leave must be applied'),
 ('ShiftStartTime',                 N'09:30',       'time',   'Leave', NULL, NULL, 1, N'Shift start (HH:mm); short leave must lie within the shift'),
 ('ShiftEndTime',                   N'18:30',       'time',   'Leave', NULL, NULL, 1, N'Shift end (HH:mm)'),
 ('LeaveApprovalLevels',            N'1',           'int',    'Leave', 1, 3, 0, N'Number of approval levels for leave'),
 ('AllowBackdatedLeave',            N'false',       'bool',   'Leave', NULL, NULL, 1, N'Allow full-day leave for past dates'),
 ('LeaveMaxBackdatedDays',          N'3',           'int',    'Leave', 0, 90, 1, N'Maximum days in the past a full-day leave may start'),
 ('AllowChangeFromDate',            N'true',        'bool',   'Leave', NULL, NULL, 1, N'Employee may change the from-date'),
 ('LeaveBalanceValidationEnabled',  N'false',       'bool',   'Leave', NULL, NULL, 1, N'Validate available balance (only where a balance is maintained)'),
 ('LeaveHolidayCalculationMode',    N'WorkingDays', 'string', 'Leave', NULL, NULL, 1, N'WorkingDays or CalendarDays'),
 ('WeeklyOffDays',                  N'Sun',         'string', 'Leave', NULL, NULL, 1, N'Comma separated weekly off days (Mon..Sun)'),
 ('AllowWithdrawApproved',          N'true',        'bool',   'Leave', NULL, NULL, 1, N'Employee may withdraw an approved leave that has not started'),
 ('LeavePendingAlertHours',         N'48',          'int',    'Leave', 1, 720, 0, N'Raise LeavePendingTooLong after this many hours pending'),
 -- Salary slips (spec AppSalarySlipSettings)
 ('SalarySlipHistoryMonths',        N'3',           'int',    'SalarySlip', 1, 36, 1, N'Months of salary slips shown (1, 3, 6, 12 or custom 1-36)'),
 ('SalarySlipVerificationRequired', N'true',        'bool',   'SalarySlip', NULL, NULL, 1, N'Card number / DOB / DOJ verification required before slips are shown'),
 ('SalarySlipOfflineCacheEnabled',  N'false',       'bool',   'SalarySlip', NULL, NULL, 1, N'Allow an encrypted offline copy in the app'),
 ('SalarySlipVerificationExpiryMinutes', N'10',     'int',    'SalarySlip', 1, 60, 1, N'Validity of a successful verification (minutes)'),
 ('SalarySlipDownloadEnabled',      N'true',        'bool',   'SalarySlip', NULL, NULL, 1, N'Allow downloading slips to the device'),
 ('SalarySlipMaxVerificationAttempts', N'5',        'int',    'SalarySlip', 1, 20, 0, N'Failed verifications before lockout'),
 ('SalarySlipLockoutMinutes',       N'30',          'int',    'SalarySlip', 1, 1440, 0, N'Verification lockout window / duration (minutes)'),
 -- Broadcast (spec AppBroadcastSettings)
 ('BroadcastEnabled',               N'true',        'bool',   'Broadcast', NULL, NULL, 1, N'Broadcast module enabled'),
 ('BroadcastDefaultPriority',       N'1',           'int',    'Broadcast', 1, 3, 1, N'Default priority (1 Normal, 2 Important, 3 Emergency)'),
 ('BroadcastAcknowledgmentRequired',N'false',       'bool',   'Broadcast', NULL, NULL, 1, N'Acknowledgment required by default'),
 ('BroadcastAlertCategory',         N'EMERGENCY',   'string', 'Broadcast', NULL, NULL, 1, N'Category code treated as emergency alert'),
 ('BroadcastRetentionDays',         N'365',         'int',    'Broadcast', 365, 3650, 0, N'Finished broadcasts older than this are purged (minimum 365)'),
 ('BroadcastAllowScheduling',       N'true',        'bool',   'Broadcast', NULL, NULL, 1, N'Allow scheduled broadcasts'),
 ('BroadcastMaxRetries',            N'5',           'int',    'Broadcast', 0, 20, 0, N'Push retries per recipient'),
 -- Permissions
 ('PermissionCacheExpiryMinutes',   N'15',          'int',    'Permissions', 1, 1440, 1, N'App re-checks its permissions after this many minutes'),
 ('OfflinePermissionValidityHours', N'72',          'int',    'Permissions', 1, 720, 1, N'Offline validity of the downloaded permission snapshot'),
 ('DynamicMenuEnabled',             N'true',        'bool',   'Permissions', NULL, NULL, 1, N'Mobile home menu built from permissions'),
 ('RequirePermissionRefreshAtLogin',N'true',        'bool',   'Permissions', NULL, NULL, 1, N'Download permissions at every online login'),
 -- Security
 ('GPSIntegrityCheckEnabled',       N'true',        'bool',   'Security', NULL, NULL, 1, N'GPS integrity checks enabled'),
 ('DetectMockLocation',             N'true',        'bool',   'Security', NULL, NULL, 1, N'Report mock-location indicators'),
 ('DetectConnectivityLoss',         N'true',        'bool',   'Security', NULL, NULL, 1, N'Record connectivity events while on duty'),
 ('GPSGapAlertMinutes',             N'15',          'int',    'Security', 1, 1440, 0, N'GPS gap during duty that raises GpsGapDuringDuty'),
 ('ConnectivityGapAlertMinutes',    N'30',          'int',    'Security', 1, 1440, 0, N'Server-observed communication gap during duty that raises ConnectivityGap'),
 ('LocationAccuracyThreshold',      N'100',         'int',    'Security', 5, 5000, 1, N'Fixes less accurate than this (m) are AccuracyLow'),
 ('MockLocationRiskThreshold',      N'3',           'int',    'Security', 1, 5, 0, N'Risk level at or above which an alert is raised'),
 ('GPSJumpSpeedThresholdKmh',       N'180',         'int',    'Security', 30, 1000, 0, N'Implied speed above this (km/h) is ImpossibleSpeed'),
 ('DeviceIntegrityCheckEnabled',    N'true',        'bool',   'Security', NULL, NULL, 1, N'Device root / tamper indicator checks enabled'),
 ('DeviceIntegrityRequired',        N'false',       'bool',   'Security', NULL, NULL, 0, N'Integrity indicators raise alerts'),
 ('TrackingAlertEnabled',           N'true',        'bool',   'Security', NULL, NULL, 0, N'Send tracking / security alerts to managers'),
 ('TrackingAlertRecipients',        N'',            'string', 'Security', NULL, NULL, 0, N'Comma separated e-mail recipients of tracking alerts'),
 ('AuditRetentionDays',             N'730',         'int',    'Retention', 365, 3650, 0, N'AppAuditEvent / device-security events older than this are archived (minimum 365)'),
 ('SecurityAlertEnabled',           N'true',        'bool',   'Security', NULL, NULL, 0, N'Security alerts enabled');

DECLARE @Added INT;
INSERT dbo.AppSettings (SettingKey, ScopeType, ScopeID, SettingValue, DataType, Category, Description, DefaultValue, MinValue, MaxValue, IsEmployeeVisible)
SELECT s.SettingKey, 'Global', NULL, s.DefaultValue, s.DataType, s.Category, s.Description, s.DefaultValue, s.MinValue, s.MaxValue, s.IsEmployeeVisible
FROM @S AS s
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppSettings AS x WHERE x.SettingKey = s.SettingKey AND x.ScopeType = 'Global');
SET @Added = @@ROWCOUNT;

-- Refresh metadata on all scopes (never the value)
UPDATE x SET x.DataType = s.DataType, x.Category = s.Category, x.Description = s.Description, x.DefaultValue = s.DefaultValue,
             x.MinValue = s.MinValue, x.MaxValue = s.MaxValue, x.IsEmployeeVisible = s.IsEmployeeVisible
FROM dbo.AppSettings AS x JOIN @S AS s ON s.SettingKey = x.SettingKey;

IF NOT EXISTS (SELECT 1 FROM dbo.AppSettingsVersion)
    INSERT dbo.AppSettingsVersion (SettingsVersionID, Version) VALUES (1, 1);
ELSE IF @Added > 0
    UPDATE dbo.AppSettingsVersion SET Version = Version + 1, UpdatedUtc = SYSUTCDATETIME() WHERE SettingsVersionID = 1;
GO

-- ------------------------------------------------------------------ 4a. Leave types
DECLARE @LT TABLE (LeaveTypeCode VARCHAR(10) PRIMARY KEY, LeaveTypeName NVARCHAR(100), LeaveTypeNameHindi NVARCHAR(100), TracksBalance BIT, SortOrder INT);
INSERT @LT VALUES
 ('CL',  N'Casual Leave',             N'आकस्मिक अवकाश',   1, 10),
 ('SL',  N'Sick Leave',               N'बीमारी अवकाश',     1, 20),
 ('EL',  N'Earned Leave',             N'अर्जित अवकाश',     1, 30),
 ('CO',  N'Compensatory Off',         N'प्रतिपूरक अवकाश',  1, 40),
 ('LWP', N'Leave Without Pay',        N'अवैतनिक अवकाश',    0, 50),
 ('SHL', N'Short Leave',              N'अल्प अवकाश',       0, 60);

INSERT dbo.AppLeaveTypeMaster (LeaveTypeCode, LeaveTypeName, LeaveTypeNameHindi, TracksBalance, SortOrder)
SELECT t.LeaveTypeCode, t.LeaveTypeName, t.LeaveTypeNameHindi, t.TracksBalance, t.SortOrder
FROM @LT AS t
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppLeaveTypeMaster AS x WHERE x.LeaveTypeCode = t.LeaveTypeCode);

UPDATE x SET x.LeaveTypeNameHindi = ISNULL(x.LeaveTypeNameHindi, t.LeaveTypeNameHindi)
FROM dbo.AppLeaveTypeMaster AS x JOIN @LT AS t ON t.LeaveTypeCode = x.LeaveTypeCode;

-- Neutral policy row per type (no limits, no backdating, no negative balance) — HR sets real limits in the portal.
INSERT dbo.AppLeavePolicy (LeaveTypeID, AllowBackdated, AllowNegativeBalance)
SELECT x.LeaveTypeID, 0, 0
FROM dbo.AppLeaveTypeMaster AS x
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppLeavePolicy AS p WHERE p.LeaveTypeID = x.LeaveTypeID);
GO

-- ------------------------------------------------------------------ 4b. Leave purposes
DECLARE @LP TABLE (PurposeCode VARCHAR(20) PRIMARY KEY, PurposeName NVARCHAR(100), NameHindi NVARCHAR(100), DefaultLeaveTypeCode VARCHAR(10) NULL,
                   RequiresEligibility BIT, AllowsAttachment BIT, AttachmentRestricted BIT, ShowMarriageFor BIT, SortOrder INT);
INSERT @LP VALUES
 ('MEDICAL',   N'Medical',       N'चिकित्सा',      'SL', 0, 1, 1, 0, 10),
 ('PERSONAL',  N'Personal Work', N'व्यक्तिगत कार्य', 'CL', 0, 0, 0, 0, 20),
 ('MARRIAGE',  N'Marriage',      N'विवाह',         NULL, 0, 1, 0, 1, 30),
 ('MATERNITY', N'Maternity',     N'मातृत्व',        NULL, 1, 1, 1, 0, 40),
 ('OTHER',     N'Other',         N'अन्य',          NULL, 0, 0, 0, 0, 50);

INSERT dbo.AppLeavePurposeMaster (PurposeCode, PurposeName, NameHindi, DefaultLeaveTypeID, RequiresEligibility, AllowsAttachment,
                                  AttachmentRestricted, ShowMarriageFor, SortOrder)
SELECT p.PurposeCode, p.PurposeName, p.NameHindi, t.LeaveTypeID, p.RequiresEligibility, p.AllowsAttachment, p.AttachmentRestricted, p.ShowMarriageFor, p.SortOrder
FROM @LP AS p
LEFT JOIN dbo.AppLeaveTypeMaster AS t ON t.LeaveTypeCode = p.DefaultLeaveTypeCode
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppLeavePurposeMaster AS x WHERE x.PurposeCode = p.PurposeCode);

UPDATE x SET x.NameHindi = ISNULL(x.NameHindi, p.NameHindi)
FROM dbo.AppLeavePurposeMaster AS x JOIN @LP AS p ON p.PurposeCode = x.PurposeCode;
GO

-- ------------------------------------------------------------------ 4c. Broadcast categories
DECLARE @BC TABLE (Code VARCHAR(30) PRIMARY KEY, NameEn NVARCHAR(100), NameHi NVARCHAR(100), DefaultPriority TINYINT, IsEmergency BIT, SortOrder INT);
INSERT @BC VALUES
 ('GENERAL',     N'General Announcement',    N'सामान्य घोषणा',        1, 0, 10),
 ('IMPORTANT',   N'Important Notice',        N'महत्वपूर्ण सूचना',      2, 0, 20),
 ('HR',          N'HR Notice',               N'मानव संसाधन सूचना',    1, 0, 30),
 ('FIELD_DUTY',  N'Field Duty Instruction',  N'फील्ड ड्यूटी निर्देश',   1, 0, 40),
 ('ATTENDANCE',  N'Attendance Notice',       N'उपस्थिति सूचना',       1, 0, 50),
 ('SAFETY',      N'Safety Notice',           N'सुरक्षा सूचना',         2, 0, 60),
 ('EMERGENCY',   N'Emergency Alert',         N'आपातकालीन चेतावनी',    3, 1, 70),
 ('MANAGEMENT',  N'Management Message',      N'प्रबंधन संदेश',         2, 0, 80);

INSERT dbo.AppBroadcastCategory (Code, NameEn, NameHi, DefaultPriority, IsEmergency, SortOrder)
SELECT c.Code, c.NameEn, c.NameHi, c.DefaultPriority, c.IsEmergency, c.SortOrder
FROM @BC AS c
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppBroadcastCategory AS x WHERE x.Code = c.Code);

UPDATE x SET x.NameHi = ISNULL(x.NameHi, c.NameHi)
FROM dbo.AppBroadcastCategory AS x JOIN @BC AS c ON c.Code = x.Code;
GO
