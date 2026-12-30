use crate::commands::*;
use crate::pages::{PageId, SHORTCUT_ORDER};
use gpui_kit::{App, KeyBinding};

pub const SHELL_KEY_CONTEXT: &str = "MtShell";

pub fn bind_shell_keys(cx: &mut App) {
    cx.bind_keys([
        KeyBinding::new("ctrl-k", OpenPalette, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("ctrl-/", OpenShortcuts, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("shift-/", OpenShortcuts, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("escape", DismissOverlay, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("alt-1", GoShortcut1, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("alt-2", GoShortcut2, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("alt-3", GoShortcut3, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("alt-4", GoShortcut4, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("alt-5", GoShortcut5, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("alt-6", GoShortcut6, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("alt-7", GoShortcut7, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("alt-8", GoShortcut8, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("alt-9", GoShortcut9, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("alt-0", GoShortcut0, Some(SHELL_KEY_CONTEXT)),
        KeyBinding::new("alt--", GoShortcutMinus, Some(SHELL_KEY_CONTEXT)),
    ]);
}

pub fn page_for_shortcut_index(index: usize) -> Option<PageId> {
    SHORTCUT_ORDER.get(index).copied()
}
