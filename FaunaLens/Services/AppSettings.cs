using Android.Content;

namespace FaunaLens.Services;

// Preferências do usuário (tema, criação automática por região) e o estado da detecção de região.
public static class AppSettings
{
    const string PreferencesName = "faunalens_settings";
    const string ThemeKey = "theme_mode";
    const string AutoRegionKey = "auto_region_packs";
    const string LastRegionKey = "region_last";
    const string PendingRegionKey = "region_pending";
    const string LastCheckKey = "region_last_check_ticks";
    const string FirstRunStageKey = "first_run_stage";
    const string PhotoKeepKey = "photo_keep_recent";

    // Etapas da configuração inicial, feita na primeira abertura: nada, esperando o acesso a arquivos, baixando a IA.
    public const int FirstRunIdle = 0;
    public const int FirstRunWaitingAccess = 1;
    public const int FirstRunDownloading = 2;

    static ISharedPreferences? Preferences() =>
        Android.App.Application.Context.GetSharedPreferences(PreferencesName, FileCreationMode.Private);

    public static int GetFirstRunStage() => Preferences()?.GetInt(FirstRunStageKey, FirstRunIdle) ?? FirstRunIdle;

    public static void SetFirstRunStage(int stage) =>
        Preferences()?.Edit()?.PutInt(FirstRunStageKey, stage)?.Apply();

    public static string GetThemeMode() =>
        ThemeModes.Normalize(Preferences()?.GetString(ThemeKey, null));

    public static void SetThemeMode(string mode) =>
        Preferences()?.Edit()?.PutString(ThemeKey, ThemeModes.Normalize(mode))?.Apply();

    // Quantas fotos capturadas manter (0 = todas). Padrão: as 5 mais recentes.
    public static int GetPhotoKeepRecent() =>
        Preferences()?.GetInt(PhotoKeepKey, PhotoRetention.KeepRecent) ?? PhotoRetention.KeepRecent;

    public static void SetPhotoKeepRecent(int keep) =>
        Preferences()?.Edit()?.PutInt(PhotoKeepKey, Math.Max(0, keep))?.Apply();

    public static bool IsAutoRegionEnabled() =>
        Preferences()?.GetBoolean(AutoRegionKey, false) ?? false;

    public static void SetAutoRegionEnabled(bool enabled) =>
        Preferences()?.Edit()?.PutBoolean(AutoRegionKey, enabled)?.Apply();

    public static RegionState GetRegionState()
    {
        var preferences = Preferences();
        return new RegionState(
            preferences?.GetString(LastRegionKey, null) ?? string.Empty,
            preferences?.GetString(PendingRegionKey, null) ?? string.Empty);
    }

    public static void SetRegionState(RegionState state) =>
        Preferences()?.Edit()?
            .PutString(LastRegionKey, state.LastRegion)?
            .PutString(PendingRegionKey, state.PendingRegion)?
            .Apply();

    public static DateTime GetLastRegionCheckUtc()
    {
        var ticks = Preferences()?.GetLong(LastCheckKey, 0L) ?? 0L;
        return ticks == 0 ? DateTime.MinValue : new DateTime(ticks, DateTimeKind.Utc);
    }

    public static void SetLastRegionCheckUtc(DateTime utc) =>
        Preferences()?.Edit()?.PutLong(LastCheckKey, utc.Ticks)?.Apply();
}
