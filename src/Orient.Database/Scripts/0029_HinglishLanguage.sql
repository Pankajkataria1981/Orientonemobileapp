-- 0029_HinglishLanguage.sql  —  Allow "hi-Latn" (Hinglish / romanised Hindi) as a preferred UI language.
-- The mobile app ships English, Hindi (Devanagari) and Hinglish; this widens the AppEmployee check constraint
-- and the SupportedLanguages app setting to include it. Idempotent; safe to re-run.
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- 1) Widen the preferred-language check constraint to include Hinglish --------------------------------
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_AppEmployee_PreferredLanguage')
    ALTER TABLE dbo.AppEmployee DROP CONSTRAINT CK_AppEmployee_PreferredLanguage;
GO
ALTER TABLE dbo.AppEmployee
    ADD CONSTRAINT CK_AppEmployee_PreferredLanguage CHECK (PreferredLanguage IN ('en', 'hi', 'hi-Latn'));
GO

-- 2) Offer Hinglish in the SupportedLanguages setting (only if it still lists just en + hi) ------------
UPDATE dbo.AppSettings
   SET SettingValue = N'en,hi,hi-Latn'
 WHERE SettingKey = 'SupportedLanguages'
   AND SettingValue IN (N'en,hi', N'en, hi');
GO
