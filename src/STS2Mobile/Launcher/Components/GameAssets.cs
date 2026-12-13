using System;
using System.IO;
using Godot;

namespace STS2Mobile.Launcher.Components;

// Android normally opens the game pack as --main-pack. A standalone
// launcher can also start with only the bootstrap pack and its own styling.
public static class GameAssets
{
    public const string MenuButtonTheme = "res://themes/main_menu_text_button.tres";
    public const string SettingsRowTheme = "res://themes/settings_screen_line_header.tres";
    public const string SettingsTabTheme = "res://themes/settings_screen_tab.tres";
    public const string FontRegular = "res://themes/kreon_regular_shared.tres";
    public const string FontBold = "res://themes/kreon_bold_shared.tres";
    public const string FontKorean =
        "res://themes/fonts/kor/gyeonggi_cheonnyeon_batang_bold_shared.tres";

    // Used only by the debug overlay: fixed-width digits stop the readout
    // twitching as values change. Falls back to the menu font if the game moves it.
    public const string FontMono = "res://themes/source_code_pro_medium_shared.tres";
    public const string SubmenuPanel = "res://images/packed/common_ui/submenu_panel.png";
    public const string SubmenuPanelShort = "res://images/packed/common_ui/submenu_panel_short.png";
    public const string CheckboxTicked =
        "res://images/atlases/ui_atlas.sprites/checkbox_ticked.tres";
    public const string CheckboxUnticked =
        "res://images/atlases/ui_atlas.sprites/checkbox_unticked.tres";
    public const string PopupPanel = "res://images/atlases/ui_atlas.sprites/popup_vertical.tres";
    public const string PopupCancelButton =
        "res://images/atlases/ui_atlas.sprites/popup_cancel_button.tres";
    public const string PopupConfirmButton =
        "res://images/atlases/ui_atlas.sprites/popup_confirm_button.tres";
    public const string BackButton = "res://images/atlases/ui_atlas.sprites/back_button.tres";
    public const string BackButtonArrow =
        "res://images/atlases/compressed.sprites/back_button_arrow.tres";
    public const string ScrollTrack =
        "res://images/packed/common_ui/small_scrollbar_track_center.png";
    public const string ScrollGrabber = "res://images/packed/common_ui/small_scrollbar_train.png";

    private static bool _mountAttempted;
    private static bool _mounted;

    public static bool Available
    {
        get
        {
            Mount();
            return _mounted;
        }
    }

    private static void Mount()
    {
        if (_mountAttempted)
            return;
        _mountAttempted = true;

        try
        {
            if (ResourceLoader.Exists(MenuButtonTheme))
            {
                _mounted = true;
                return;
            }

            var pck = Path.Combine(OS.GetDataDir(), "game", "SlayTheSpire2.pck");
            if (!File.Exists(pck))
            {
                PatchHelper.Log(
                    "[GameAssets] game pack not downloaded yet, using launcher styling"
                );
                return;
            }

            // replaceFiles: false keeps the bootstrap project.godot in charge, so
            // mounting cannot disturb the engine configuration the launcher runs on.
            _mounted = ProjectSettings.LoadResourcePack(pck, replaceFiles: false);
            PatchHelper.Log(
                _mounted
                    ? "[GameAssets] mounted game pack, using in-game themes"
                    : "[GameAssets] LoadResourcePack refused the game pack"
            );
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[GameAssets] mount failed: {ex.Message}");
        }
    }

    public static T Load<T>(string path)
        where T : Resource
    {
        if (!Available)
            return null;

        try
        {
            if (!ResourceLoader.Exists(path))
            {
                PatchHelper.Log($"[GameAssets] missing after update: {path}");
                return null;
            }

            return ResourceLoader.Load<T>(path);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[GameAssets] load failed for {path}: {ex.Message}");
            return null;
        }
    }
}
