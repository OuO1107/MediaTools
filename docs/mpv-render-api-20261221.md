# libmpv render API verification (2026-12-21)

Locked asset: `mpv-dev-lgpl-x86_64-20261221-git-af4a2cd749.7z`, SHA-256 `49fd21e4abf58b61a0616e2a5b00ee894f380a694bdbcf25c087d6e4ebb04e3d`.

The package contains `include/mpv/client.h`, `include/mpv/render.h`, `include/mpv/render_gl.h`, `include/mpv/stream_cb.h`, `libmpv.dll.a`, and `libmpv-2.dll`; it does not contain `render_d3d11.h`. `render.h` defines `mpv_render_context_create`, `mpv_render_context_render`, `mpv_render_context_free`, `MPV_RENDER_API_TYPE_SW`, and SW target tags 17 (`SW_SIZE`), 18 (`SW_FORMAT`), 19 (`SW_STRIDE`), and 20 (`SW_POINTER`).

`MpvSoftwarePlayer` uses these package-defined ABI exports dynamically from the user dependency path. It creates one `mpv_handle`, sets `vo=libmpv`, `hwdec=auto-safe`, initializes, loads the media, creates an SW render context, renders into a pinned frame buffer, reads `time-pos`/`hwdec-current`/`vo`, and destroys render context before the handle. No `mpv.exe` is started.

The local minimum proof against the generated 1920x1080 HEVC file is `evidence/final-20261221/mpv-proof.log`: 60 consecutive `render=True` frames with 8,294,400-byte buffers and advancing `time-pos`; the environment reported `hw=no` and `vo=unknown` at immediate startup, so this is not hardware-decoder PASS evidence.
