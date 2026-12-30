# Local Patch: gpui-fast-windows 0.1.25 + upstream PR #321

- Upstream crate: `gpui-fast-windows = "0.1.25"` (Apache-2.0, https://github.com/longbridge/gpui-fast)
- Upstream PR: https://github.com/longbridge/gpui-fast/pull/321 (`16e6280b98d602e7fdcec1340726aee08a9d9194`, linked from `longbridge/gpui-kit#5334`)
- Change scope: `src/events.rs` (`handle_timer_msg`) + `src/fast/app_borrow.rs` (`run_tasks_in_move_loop`), holding back `SIZE_MOVE_LOOP_TIMER_ID` foreground task execution while `gpui::app_is_borrowed()` is true.
- Removal condition: remove this directory and `[patch.crates-io]` from `desktop/Cargo.toml` once `gpui-fast >= 0.1.26` is published with PR #321 included and `gpui-kit` / workspace lockfile upgrades to it.
