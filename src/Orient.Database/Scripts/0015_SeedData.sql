-- orient:reapply-on-change
-- =====================================================================================================
-- 0015_SeedData.sql  —  Reference data only. NO employees, NO passwords, NO transactional data.
-- Idempotent: inserts missing rows; refreshes descriptive metadata; NEVER overwrites values an administrator
-- may have changed (setting values, role scope of existing roles, company profile, department names).
-- Role names / permission codes / setting keys must match Orient.Domain (Security.cs, SettingKeys.cs).
-- =====================================================================================================

-- ------------------------------------------------------------------ Roles
-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

DECLARE @Roles TABLE (RoleName NVARCHAR(50) PRIMARY KEY, DataScope VARCHAR(10), Description NVARCHAR(300));
INSERT @Roles VALUES
 (N'SuperAdmin',   'all',  N'Full control of the system including roles and permissions'),
 (N'Admin',        'all',  N'System administration (all functions except role/permission management)'),
 (N'HRManager',    'all',  N'Attendance and employee management'),
 (N'FleetManager', 'all',  N'Fuel, vehicles and fuel verification'),
 (N'Supervisor',   'team', N'Plans and approves visits, monitors own team (direct reports)'),
 (N'Auditor',      'all',  N'Read-only access to all records and the audit log'),
 (N'Employee',     'self', N'Field employee using the mobile app');

INSERT dbo.AppRole (RoleName, DataScope, Description, IsSystem, IsActive)
SELECT r.RoleName, r.DataScope, r.Description, 1, 1
FROM @Roles AS r
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppRole AS x WHERE x.RoleName = r.RoleName);

UPDATE x SET x.IsSystem = 1, x.Description = ISNULL(x.Description, r.Description)
FROM dbo.AppRole AS x JOIN @Roles AS r ON r.RoleName = x.RoleName;
GO

-- ------------------------------------------------------------------ Permissions
DECLARE @Perms TABLE (PermissionCode VARCHAR(64) PRIMARY KEY, Category NVARCHAR(50), Description NVARCHAR(300));
INSERT @Perms VALUES
 ('mobile.use',            N'Mobile',     N'Use the mobile app (own attendance, duty, visits, fuel)'),
 ('tracking.view.live',    N'Tracking',   N'View live locations'),
 ('tracking.view.history', N'Tracking',   N'View route history / playback'),
 ('attendance.view',       N'Attendance', N'View attendance records'),
 ('attendance.verify',     N'Attendance', N'Verify / reject flagged attendance'),
 ('attendance.correct',    N'Attendance', N'Approve attendance corrections'),
 ('visit.view',            N'Visits',     N'View visits'),
 ('visit.plan',            N'Visits',     N'Plan / assign visits'),
 ('visit.approve',         N'Visits',     N'Approve / reject visits'),
 ('fuel.view',             N'Fuel',       N'View fuel transactions'),
 ('fuel.verify',           N'Fuel',       N'Verify / reject fuel transactions, resolve fuel alerts'),
 ('vehicle.manage',        N'Fuel',       N'Maintain vehicles, assignments and fuel stations'),
 ('alert.view',            N'Alerts',     N'View alerts'),
 ('alert.manage',          N'Alerts',     N'Acknowledge / resolve alerts'),
 ('employee.view',         N'Admin',      N'View employees'),
 ('employee.manage',       N'Admin',      N'Create / edit / deactivate employees, reset passwords'),
 ('device.manage',         N'Admin',      N'Approve / revoke devices'),
 ('role.manage',           N'Admin',      N'Manage roles and permissions'),
 ('settings.manage',       N'Admin',      N'Change system settings'),
 ('audit.view',            N'Admin',      N'View the audit log and verify the hash chain'),
 ('report.view',           N'Reports',    N'View reports and dashboard'),
 ('report.export',         N'Reports',    N'Export reports (Excel / PDF / CSV)'),
 ('app.release.manage',    N'Admin',      N'Upload / publish mobile app releases'),
 ('company.manage',        N'Admin',      N'Edit company profile and logo'),
 ('evidence.view',         N'Evidence',   N'View evidence photos / documents');

INSERT dbo.AppPermission (PermissionCode, Category, Description)
SELECT p.PermissionCode, p.Category, p.Description
FROM @Perms AS p
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppPermission AS x WHERE x.PermissionCode = p.PermissionCode);

UPDATE x SET x.Category = p.Category, x.Description = p.Description
FROM dbo.AppPermission AS x JOIN @Perms AS p ON p.PermissionCode = x.PermissionCode;
GO

-- ------------------------------------------------------------------ Role → permission (only adds; never removes admin changes)
DECLARE @Map TABLE (RoleName NVARCHAR(50), PermissionCode VARCHAR(64), PRIMARY KEY (RoleName, PermissionCode));

-- SuperAdmin: everything
INSERT @Map SELECT N'SuperAdmin', PermissionCode FROM dbo.AppPermission;
-- Admin: everything except role.manage
INSERT @Map SELECT N'Admin', PermissionCode FROM dbo.AppPermission WHERE PermissionCode <> 'role.manage';
INSERT @Map VALUES
 -- HRManager: attendance + employees
 (N'HRManager', 'attendance.view'), (N'HRManager', 'attendance.verify'), (N'HRManager', 'attendance.correct'),
 (N'HRManager', 'employee.view'), (N'HRManager', 'employee.manage'), (N'HRManager', 'tracking.view.live'),
 (N'HRManager', 'visit.view'), (N'HRManager', 'alert.view'), (N'HRManager', 'report.view'), (N'HRManager', 'report.export'),
 (N'HRManager', 'evidence.view'),
 -- FleetManager: fuel + vehicles
 (N'FleetManager', 'fuel.view'), (N'FleetManager', 'fuel.verify'), (N'FleetManager', 'vehicle.manage'),
 (N'FleetManager', 'employee.view'), (N'FleetManager', 'alert.view'), (N'FleetManager', 'alert.manage'),
 (N'FleetManager', 'report.view'), (N'FleetManager', 'report.export'), (N'FleetManager', 'evidence.view'),
 -- Supervisor: visits plan/approve + tracking + attendance view (team scope)
 (N'Supervisor', 'visit.view'), (N'Supervisor', 'visit.plan'), (N'Supervisor', 'visit.approve'),
 (N'Supervisor', 'tracking.view.live'), (N'Supervisor', 'tracking.view.history'), (N'Supervisor', 'attendance.view'),
 (N'Supervisor', 'fuel.view'), (N'Supervisor', 'employee.view'), (N'Supervisor', 'alert.view'), (N'Supervisor', 'alert.manage'),
 (N'Supervisor', 'report.view'), (N'Supervisor', 'evidence.view'),
 -- Auditor: read-only + audit
 (N'Auditor', 'tracking.view.live'), (N'Auditor', 'tracking.view.history'), (N'Auditor', 'attendance.view'),
 (N'Auditor', 'visit.view'), (N'Auditor', 'fuel.view'), (N'Auditor', 'alert.view'), (N'Auditor', 'employee.view'),
 (N'Auditor', 'audit.view'), (N'Auditor', 'report.view'), (N'Auditor', 'report.export'), (N'Auditor', 'evidence.view'),
 -- Employee: mobile only
 (N'Employee', 'mobile.use');

INSERT dbo.AppRolePermission (RoleID, PermissionID)
SELECT r.RoleID, p.PermissionID
FROM @Map AS m
JOIN dbo.AppRole AS r ON r.RoleName = m.RoleName
JOIN dbo.AppPermission AS p ON p.PermissionCode = m.PermissionCode
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppRolePermission AS x WHERE x.RoleID = r.RoleID AND x.PermissionID = p.PermissionID);
GO

-- ------------------------------------------------------------------ Settings (defaults from Orient.Domain/SettingKeys.cs)
DECLARE @S TABLE (SettingKey VARCHAR(100) PRIMARY KEY, DefaultValue NVARCHAR(1000), DataType VARCHAR(10), Category VARCHAR(30),
                  MinValue DECIMAL(18,4) NULL, MaxValue DECIMAL(18,4) NULL, IsEmployeeVisible BIT, Description NVARCHAR(500));
INSERT @S VALUES
 -- Tracking
 ('GPSUpdateIntervalSeconds',   N'300',   'int',     'Tracking', 30, 3600, 1, N'Seconds between GPS fixes while ON duty'),
 ('GPSUpdateIntervalOffDutySeconds', N'900', 'int',  'Tracking', 60, 7200, 1, N'Seconds between GPS fixes while OFF duty (safety tracking)'),
 ('GPSTrackingEnabled',         N'true',  'bool',    'Tracking', NULL, NULL, 1, N'Master switch for background GPS tracking'),
 ('OffDutyTrackingEnabled',     N'false', 'bool',    'Tracking', NULL, NULL, 1, N'Track location for safety even when the employee is not on duty (off by default; enable per employee/department for those who need it)'),
 ('TrackingDutyStartLocal',     N'08:00', 'time',    'Tracking', NULL, NULL, 1, N'Earliest local time (HH:mm) duty/tracking may start'),
 ('TrackingDutyEndLocal',       N'21:00', 'time',    'Tracking', NULL, NULL, 1, N'Local time (HH:mm) the duty window ends'),
 ('AutoEndDutyAtWindowEnd',     N'true',  'bool',    'Tracking', NULL, NULL, 1, N'Automatically end duty (and tracking) at the end of the duty window'),
 ('MinimumGPSAccuracyMeters',   N'50',    'int',     'Tracking', 5, 1000, 1, N'Fixes less accurate than this are flagged / retried'),
 ('StaleLocationFactor',        N'2',     'decimal', 'Tracking', 1, 20, 0, N'Location is stale when older than interval x factor'),
 ('OfflineAfterMinutes',        N'60',    'int',     'Tracking', 5, 1440, 0, N'Device considered offline after this many minutes without contact'),
 ('AllowConcurrentDutySessions',N'false', 'bool',    'Tracking', NULL, NULL, 1, N'Allow more than one active duty session per employee'),
 ('GpsGapFactor',               N'3',     'decimal', 'Tracking', 1.5, 50, 0, N'Gap between fixes longer than interval x factor breaks the route line'),
 -- Geofence / location
 ('GeofenceRadiusMeters',       N'200',   'int',     'Geofence', 10, 10000, 1, N'Default geofence radius for reporting locations'),
 ('BlockMockLocation',          N'true',  'bool',    'Geofence', NULL, NULL, 1, N'Block submissions when a mock location is detected'),
 ('BlockRootedDevices',         N'false', 'bool',    'Geofence', NULL, NULL, 1, N'Block rooted devices (false = flag only)'),
 -- Evidence / face
 ('EnableFaceVerification',     N'true',  'bool',    'Evidence', NULL, NULL, 1, N'Enable face detection / verification on selfies'),
 ('EnableLivenessCheck',        N'true',  'bool',    'Evidence', NULL, NULL, 1, N'Enable on-device liveness check'),
 ('LivenessMode',               N'head',  'string',  'Evidence', NULL, NULL, 1, N'Liveness action: head (turn head), blink (blink eyes), or any (either)'),
 ('RequireAttendanceSelfie',    N'true',  'bool',    'Evidence', NULL, NULL, 1, N'Selfie required for attendance'),
 ('RequireDutyStartSelfie',     N'false', 'bool',    'Evidence', NULL, NULL, 1, N'Selfie required when starting duty'),
 ('RequireVisitSelfie',         N'true',  'bool',    'Evidence', NULL, NULL, 1, N'Selfie required at visit check-in'),
 ('RequireFuelSelfie',          N'true',  'bool',    'Evidence', NULL, NULL, 1, N'Selfie required for fuel entries'),
 ('PhotoCompressionQuality',    N'80',    'int',     'Evidence', 40, 100, 1, N'JPEG quality for captured photos'),
 ('PhotoMaxDimension',          N'1600',  'int',     'Evidence', 640, 4096, 1, N'Maximum photo width/height in pixels'),
 -- OCR
 ('EnableDeviceOCR',            N'true',  'bool',    'OCR', NULL, NULL, 1, N'On-device OCR (ML Kit)'),
 ('EnableServerOCR',            N'true',  'bool',    'OCR', NULL, NULL, 1, N'Server OCR (in-house vision model)'),
 ('MinimumOCRConfidence',       N'0.70',  'decimal', 'OCR', 0, 1, 1, N'OCR values below this confidence must be confirmed'),
 ('EnableManualCorrection',     N'true',  'bool',    'OCR', NULL, NULL, 1, N'Employee may correct OCR values'),
 ('RequireCorrectionReason',    N'true',  'bool',    'OCR', NULL, NULL, 1, N'A reason is required when an OCR value is corrected'),
 -- Fuel
 ('FuelCalculationTolerance',   N'1.00',  'decimal', 'Fuel', 0, 1000, 1, N'Allowed difference (INR) between rate x quantity and amount'),
 ('FuelAlertThreshold',         N'60',    'int',     'Fuel', 0, 100, 0, N'Risk score at or above which a fuel alert is raised'),
 ('FuelMinHoursBetweenRefills', N'12',    'int',     'Fuel', 0, 168, 0, N'Refills of the same vehicle closer than this are flagged'),
 ('FuelMaxDailyKm',             N'600',   'int',     'Fuel', 10, 5000, 0, N'Odometer distance per day above this is flagged'),
 ('FuelEfficiencyDeviationPct', N'35',    'int',     'Fuel', 1, 100, 0, N'Efficiency deviation vs. vehicle history (%) that is flagged'),
 ('FuelStationMaxDistanceMeters',N'500',  'int',     'Fuel', 50, 50000, 0, N'Max distance from a known fuel station before flagging'),
 ('AllowDelayedReceiptHours',   N'48',    'int',     'Fuel', 0, 720, 1, N'Hours within which a deferred receipt may be added'),
 -- Visit
 ('VisitMinDurationMinutes',    N'5',     'int',     'Visit', 0, 480, 1, N'Visits shorter than this are flagged'),
 ('VisitMaxOpenHours',          N'10',    'int',     'Visit', 1, 48, 1, N'Visits not checked out after this many hours are flagged'),
 ('VisitLocationToleranceMeters',N'300',  'int',     'Visit', 10, 50000, 0, N'Allowed distance between check-in and planned/party location'),
 -- Offline / sync
 ('OfflineLoginExpiryHours',    N'72',    'int',     'Sync', 1, 720, 1, N'Hours the app may be unlocked offline after the last online login'),
 ('SyncRetryIntervalMinutes',   N'15',    'int',     'Sync', 1, 1440, 1, N'Periodic synchronisation interval'),
 ('MaximumOfflineStorageMB',    N'1024',  'int',     'Sync', 100, 32768, 1, N'Warn the user when offline storage exceeds this size'),
 ('GpsBatchSize',               N'200',   'int',     'Sync', 10, 1000, 1, N'GPS points per upload batch'),
 -- Security
 ('MaxFailedLogins',            N'5',     'int',     'Security', 0, 50, 0, N'Failed logins before lockout (0 = no lockout)'),
 ('LockoutMinutes',             N'30',    'int',     'Security', 1, 1440, 0, N'Lockout duration'),
 ('PasswordExpiryDays',         N'0',     'int',     'Security', 0, 3650, 0, N'Password expiry in days (0 = never)'),
 ('PasswordMinLength',          N'8',     'int',     'Security', 8, 128, 1, N'Minimum password length'),
 ('AccessTokenMinutes',         N'30',    'int',     'Security', 5, 240, 0, N'Access token lifetime (minutes)'),
 ('RefreshTokenDays',           N'30',    'int',     'Security', 1, 365, 0, N'Refresh token lifetime (days)'),
 ('SingleDeviceRestriction',    N'true',  'bool',    'Security', NULL, NULL, 0, N'Restrict each employee to registered device(s)'),
 ('MaxDevicesPerEmployee',      N'1',     'int',     'Security', 1, 10, 0, N'Maximum approved devices per employee'),
 ('AutoApproveFirstDevice',     N'true',  'bool',    'Security', NULL, NULL, 0, N'Approve the first device of an employee automatically'),
 -- Retention
 ('GPSDataRetentionDays',       N'180',   'int',     'Retention', 30, 3650, 0, N'GPS rows older than this are moved to the archive'),
 ('RouteHistoryRetentionDays',  N'365',   'int',     'Retention', 90, 3650, 0, N'Archived GPS rows older than this are purged'),
 ('PhotoRetentionDays',         N'400',   'int',     'Retention', 365, 3650, 0, N'Evidence files older than this may be deleted (closed transactions only)'),
 ('TransactionRetentionDays',   N'400',   'int',     'Retention', 365, 3650, 0, N'Attendance/visit/fuel records are kept at least this long (>= 365 mandatory)'),
 ('PhotoOffloadEnabled',        N'false', 'bool',    'Retention', NULL, NULL, 0, N'Remove evidence files from THIS server once the office archive agent holds a checksum-verified copy (off until the agent is proven running)'),
 ('PhotoOffloadAfterDays',      N'30',    'int',     'Retention', 7, 3650, 0, N'Days after capture before an archived evidence file is removed from this server; the office archive keeps the master copy and can restore on request'),
 -- UX
 ('SupportedLanguages',         N'en,hi,hi-Latn', 'string',  'UX', NULL, NULL, 1, N'Comma separated UI languages'),
 ('EnableVoiceGuidance',        N'true',  'bool',    'UX', NULL, NULL, 1, N'Spoken guidance in the app'),
 ('TimeZoneId',                 N'India Standard Time', 'string', 'UX', NULL, NULL, 1, N'Business time zone used to derive local dates');

INSERT dbo.AppSettings (SettingKey, ScopeType, ScopeID, SettingValue, DataType, Category, Description, DefaultValue, MinValue, MaxValue, IsEmployeeVisible)
SELECT s.SettingKey, 'Global', NULL, s.DefaultValue, s.DataType, s.Category, s.Description, s.DefaultValue, s.MinValue, s.MaxValue, s.IsEmployeeVisible
FROM @S AS s
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppSettings AS x WHERE x.SettingKey = s.SettingKey AND x.ScopeType = 'Global');

-- Refresh metadata on all scopes (never the value)
UPDATE x SET x.DataType = s.DataType, x.Category = s.Category, x.Description = s.Description, x.DefaultValue = s.DefaultValue,
             x.MinValue = s.MinValue, x.MaxValue = s.MaxValue, x.IsEmployeeVisible = s.IsEmployeeVisible
FROM dbo.AppSettings AS x JOIN @S AS s ON s.SettingKey = x.SettingKey;

IF NOT EXISTS (SELECT 1 FROM dbo.AppSettingsVersion)
    INSERT dbo.AppSettingsVersion (SettingsVersionID, Version) VALUES (1, 1);
GO

-- ------------------------------------------------------------------ Visit types & purposes
DECLARE @VT TABLE (VisitTypeCode VARCHAR(30) PRIMARY KEY, VisitTypeName NVARCHAR(100), VisitTypeNameHindi NVARCHAR(100), SortOrder INT);
INSERT @VT VALUES
 ('CUSTOMER',   N'Customer Visit',       N'ग्राहक भेंट',            10),
 ('VENDOR',     N'Vendor Visit',         N'विक्रेता भेंट',          20),
 ('FACTORY',    N'Factory Visit',        N'फैक्ट्री भेंट',          30),
 ('SITE',       N'Site Inspection',      N'साइट निरीक्षण',          40),
 ('GOVT',       N'Government Office',    N'सरकारी कार्यालय',        50),
 ('BANK',       N'Bank',                 N'बैंक',                   60),
 ('COLLECTION', N'Collection / Delivery',N'संग्रह / वितरण',         70),
 ('OTHER',      N'Other Official Work',  N'अन्य आधिकारिक कार्य',    80);

INSERT dbo.AppVisitTypeMaster (VisitTypeCode, VisitTypeName, VisitTypeNameHindi, SortOrder)
SELECT v.VisitTypeCode, v.VisitTypeName, v.VisitTypeNameHindi, v.SortOrder
FROM @VT AS v
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppVisitTypeMaster AS x WHERE x.VisitTypeCode = v.VisitTypeCode);

UPDATE x SET x.VisitTypeNameHindi = ISNULL(x.VisitTypeNameHindi, v.VisitTypeNameHindi)
FROM dbo.AppVisitTypeMaster AS x JOIN @VT AS v ON v.VisitTypeCode = x.VisitTypeCode;

-- Generic purposes (not tied to a visit type). Administrators can add more in the portal.
DECLARE @VP TABLE (PurposeCode VARCHAR(30) PRIMARY KEY, PurposeName NVARCHAR(100), PurposeNameHindi NVARCHAR(100), SortOrder INT);
INSERT @VP VALUES
 ('SALES_MEETING', N'Sales / Business Meeting', N'बिक्री / व्यावसायिक बैठक', 10),
 ('ORDER',         N'Order Booking',            N'ऑर्डर बुकिंग',             20),
 ('PAYMENT',       N'Payment Collection',       N'भुगतान संग्रह',            30),
 ('DELIVERY',      N'Material Delivery',        N'माल वितरण',               40),
 ('PICKUP',        N'Material Pickup',          N'माल उठाना',               50),
 ('INSPECTION',    N'Inspection / Audit',       N'निरीक्षण / ऑडिट',          60),
 ('DOCUMENTS',     N'Documentation / Submission', N'दस्तावेज़ / जमा करना',   70),
 ('FOLLOW_UP',     N'Follow-up',                N'अनुवर्ती कार्य',            80),
 ('OTHER',         N'Other',                    N'अन्य',                    90);

INSERT dbo.AppVisitPurposeMaster (PurposeCode, PurposeName, PurposeNameHindi, SortOrder)
SELECT p.PurposeCode, p.PurposeName, p.PurposeNameHindi, p.SortOrder
FROM @VP AS p
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppVisitPurposeMaster AS x WHERE x.PurposeCode = p.PurposeCode);
GO

-- ------------------------------------------------------------------ Company profile (placeholder; edited by admin)
IF NOT EXISTS (SELECT 1 FROM dbo.AppCompanyProfile)
    INSERT dbo.AppCompanyProfile (CompanyProfileID, CompanyName) VALUES (1, N'Orient Fashions');
GO

-- ------------------------------------------------------------------ Default department
IF NOT EXISTS (SELECT 1 FROM dbo.AppDepartment WHERE DepartmentCode = N'HO')
    INSERT dbo.AppDepartment (DepartmentCode, DepartmentName, DepartmentNameHindi) VALUES (N'HO', N'Head Office', N'प्रधान कार्यालय');
GO
