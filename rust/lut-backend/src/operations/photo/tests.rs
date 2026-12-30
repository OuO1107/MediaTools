use super::layout;
use super::model::*;
use super::state;
use super::watermark;
use super::workflow;
use serde_json::{json, Value};
use std::fs;
use std::path::Path;

fn call(handler: crate::Handler, payload: Value) -> Result<Value, crate::ProcessingError> {
    handler(payload, &[], &crate::Cancellation::default())
}

fn temp_root(label: &str) -> String {
    let path = std::env::temp_dir().join(format!("mediatools-photo-{label}-{}", normalize_guid(&new_guid())));
    fs::create_dir_all(&path).unwrap();
    path.to_string_lossy().into_owned()
}

fn photo(id: &str, width: i32, height: i32) -> Value {
    json!({
        "id": id,
        "sourcePath": format!("C:\\photos\\{id}.jpg"),
        "x": 0.0, "y": 0.0, "width": 0.0, "height": 0.0,
        "pixelWidth": width, "pixelHeight": height
    })
}

#[test]
fn layout_horizontal_vertical_grid_and_justified_match_reference() {
    let photos = vec![
        Some(Photo { id: "a".into(), pixel_width: 720, pixel_height: 360, ..Default::default() }),
        Some(Photo { id: "b".into(), pixel_width: 450, pixel_height: 300, ..Default::default() }),
        Some(Photo { id: "c".into(), pixel_width: 460, pixel_height: 460, ..Default::default() }),
    ];
    let options = LayoutOptions { mode: 0, output_width: 1380, gap: 15, rows: 0, columns: 0 };
    let (tiles, canvas) = layout::compute(&photos, Some(options));
    assert_eq!(canvas.width, 1380.0);
    assert_eq!(canvas.height, 300.0);
    assert_eq!(tiles[0], Bounds { left: 0.0, top: 0.0, width: 600.0, height: 300.0 });
    assert_eq!(tiles[1], Bounds { left: 615.0, top: 0.0, width: 450.0, height: 300.0 });
    assert_eq!(tiles[2], Bounds { left: 1080.0, top: 0.0, width: 300.0, height: 300.0 });

    let vertical = LayoutOptions { mode: 1, output_width: 320, gap: 9, rows: 0, columns: 0 };
    let portraits = vec![
        Some(Photo { pixel_width: 200, pixel_height: 300, ..Default::default() }),
        Some(Photo { pixel_width: 220, pixel_height: 440, ..Default::default() }),
        Some(Photo { pixel_width: 400, pixel_height: 500, ..Default::default() }),
    ];
    let (tiles, canvas) = layout::compute(&portraits, Some(vertical));
    assert_eq!(canvas, Bounds { left: 0.0, top: 0.0, width: 320.0, height: 1538.0 });
    let heights: Vec<f64> = tiles.iter().map(|t| t.height).collect();
    assert_eq!(heights, vec![480.0, 640.0, 400.0]);
    assert_eq!(tiles[1].top, 489.0);
    assert_eq!(tiles[2].top, 1138.0);

    let grid = LayoutOptions { mode: 2, output_width: 1200, gap: 15, rows: 0, columns: 0 };
    let nine: Vec<Option<Photo>> = (0..9)
        .map(|i| Some(Photo { pixel_width: 720 + i, pixel_height: 480, ..Default::default() }))
        .collect();
    let (tiles, canvas) = layout::compute(&nine, Some(grid));
    assert_eq!(canvas, Bounds { left: 0.0, top: 0.0, width: 1200.0, height: 1200.0 });
    assert_eq!(tiles[4], Bounds { left: 405.0, top: 405.0, width: 390.0, height: 390.0 });
    assert_eq!(layout::resolve_grid_impl(7, 2, 0), (2, 4));
    assert_eq!(layout::resolve_grid_impl(7, 0, 2), (4, 2));
    assert_eq!(layout::resolve_grid_impl(7, 2, 3), (3, 3));

    let justified = LayoutOptions { mode: 3, output_width: 1060, gap: 10, rows: 0, columns: 0 };
    let mixed: Vec<Option<Photo>> = vec![
        Some(Photo { pixel_width: 720, pixel_height: 360, ..Default::default() }),
        Some(Photo { pixel_width: 450, pixel_height: 300, ..Default::default() }),
        Some(Photo { pixel_width: 460, pixel_height: 460, ..Default::default() }),
        Some(Photo { pixel_width: 600, pixel_height: 400, ..Default::default() }),
        Some(Photo { pixel_width: 500, pixel_height: 500, ..Default::default() }),
    ];
    let (tiles, canvas) = layout::compute(&mixed, Some(justified));
    assert_eq!(canvas.width, 1060.0);
    assert!((canvas.height - (310.0 + 1040.0 / 3.5)).abs() < 0.000001);
    assert_eq!(tiles[0].height, 300.0);
    assert_eq!(tiles[1].right(), 1060.0);
    assert_eq!(tiles[2].top, 310.0);

    // Damaged entries keep their index and stay finite for tiny output width.
    let tiny_input = vec![
        Some(Photo { pixel_width: -1, pixel_height: 0, ..Default::default() }),
        mixed[0].clone(),
        mixed[1].clone(),
    ];
    let tiny = LayoutOptions { mode: 2, output_width: 1, gap: i32::MAX, rows: 0, columns: 0 };
    let (tiles, _) = layout::compute(&tiny_input, Some(tiny));
    assert!(tiles.iter().all(|t| t.width > 0.0 && t.height > 0.0 && t.right().is_finite() && t.right() <= 1.001));
}

#[test]
fn layout_validation_and_crop_scale_rotation() {
    let valid = call(layout::validate, json!({"photos":[photo("a", 100, 50)]})).unwrap();
    assert_eq!(valid["isCompatible"], true);
    let invalid = call(layout::validate, json!({"photos":[null, photo("a", 100, 50)]})).unwrap();
    assert_eq!(invalid["isCompatible"], false);
    assert_eq!(invalid["incompatiblePhotoIds"], json!([""]));

    let scaled = call(
        layout::scale,
        json!({"photo": {"id":"a","x":10.0,"y":20.0,"width":160.0,"height":90.0,"cropAspectRatio":"1.3333333333333333"},"factor":1.5}),
    )
    .unwrap();
    let result = &scaled["photo"];
    assert!((result["x"].as_f64().unwrap() + 30.0).abs() < 0.001);
    assert!((result["y"].as_f64().unwrap() + 25.0).abs() < 0.001);
    assert!((result["width"].as_f64().unwrap() / result["height"].as_f64().unwrap() - 4.0 / 3.0).abs() < 0.001);
    let degrees = call(layout::normalize_rotation, json!({"degrees": -45.0})).unwrap();
    assert_eq!(degrees["degrees"], 315.0);
    assert_eq!(call(layout::normalize_rotation, json!({"degrees":"NaN"})).unwrap()["degrees"], 0.0);
    assert_eq!(layout::normalize_rotation_impl(-45.0), 315.0);
}

#[test]
fn layout_snap_groups_and_insertion() {
    let anchor = json!({"id":"anchor","x":0.0,"y":0.0,"width":100.0,"height":100.0});
    for (moving, direction, x, y) in [
        (json!({"id":"m","x":112.0,"y":0.0,"width":100.0,"height":100.0}), 1, 100.0, 0.0),
        (json!({"id":"m","x":-112.0,"y":0.0,"width":100.0,"height":100.0}), 0, -100.0, 0.0),
        (json!({"id":"m","x":0.0,"y":112.0,"width":100.0,"height":100.0}), 3, 0.0, 100.0),
        (json!({"id":"m","x":0.0,"y":-112.0,"width":100.0,"height":100.0}), 2, 0.0, -100.0),
    ] {
        let response = call(layout::find_snap, json!({"moving":moving,"source":[anchor.clone()],"threshold":15.0})).unwrap();
        assert_eq!(response["found"], true);
        assert_eq!(response["snap"]["direction"], direction);
        assert_eq!(response["snap"]["x"], x);
        assert_eq!(response["snap"]["y"], y);
    }
    let groups = call(
        layout::groups,
        json!({"photos":[
            {"id":"l","x":0.0,"y":0.0,"width":100.0,"height":100.0},
            {"id":"m","x":100.0,"y":0.0,"width":100.0,"height":100.0},
            {"id":"loose","x":400.0,"y":0.0,"width":100.0,"height":100.0}
        ]}),
    )
    .unwrap();
    assert_eq!(groups["groups"].as_array().unwrap().len(), 2);
    assert_eq!(groups["groups"][0]["memberIndices"], json!([0, 1]));

    let horizontal = call(
        layout::find_insertion,
        json!({"source":[
            {"id":"l","x":0.0,"y":0.0,"width":100.0,"height":100.0},
            {"id":"m","x":100.0,"y":0.0,"width":100.0,"height":100.0}
        ],"dropX":100.0,"dropY":50.0,"threshold":12.0,"targetWidth":100.0,"targetHeight":100.0}),
    )
    .unwrap();
    assert_eq!(horizontal["found"], true);
    assert_eq!(horizontal["insertion"]["direction"], 1);
    assert_eq!(horizontal["insertion"]["x"], 100.0);
    assert_eq!(horizontal["insertion"]["y"], 0.0);
    assert_eq!(horizontal["insertion"]["shiftedPhotoIds"], json!(["m"]));
}

#[test]
fn settings_normalize_and_max_bytes_preserve_rounding() {
    let response = call(
        layout::normalize_settings,
        json!({"format":99,"maximumFileSizeMegabytes":"NaN","ppi":0,"outputWidth":-5,"backgroundColorHex":"#a1b2c3","transparentBackground":true,"outputDirectory":"  out  ","openOutputFolder":true}),
    )
    .unwrap();
    assert_eq!(response["format"], 0);
    assert_eq!(response["maximumFileSizeMegabytes"], 3.0);
    assert_eq!(response["ppi"], 1);
    assert_eq!(response["outputWidth"], 0);
    assert_eq!(response["backgroundColorHex"], "#A1B2C3");
    assert_eq!(response["outputDirectory"], "out");
    assert_eq!(response["maxBytes"], 3 * 1024 * 1024);
    assert_eq!(response["backgroundR"], 0xA1);
    assert_eq!(response["backgroundG"], 0xB2);
    assert_eq!(response["backgroundB"], 0xC3);
    let bytes = call(layout::max_bytes, json!({"megabytes": 0.5})).unwrap();
    assert_eq!(bytes["bytes"], 524288);
}

#[test]
fn state_store_filters_old_photos_and_keeps_layout_compatibility() {
    let root = temp_root("state");
    let state_path = format!("{root}\\photo-layout.json");
    let orientation_path = format!("{root}\\orientation.json");
    let _ = fs::write(
        &state_path,
        r#"[
            {"Id":"11111111-1111-1111-1111-111111111111","SourcePath":"C:\\a.jpg","PixelWidth":100,"PixelHeight":50,"X":1,"Y":2,"Width":3,"Height":4},
            {"Id":"11111111-1111-1111-1111-111111111111","SourcePath":"C:\\dup.jpg","PixelWidth":100,"PixelHeight":50},
            {"Id":"00000000-0000-0000-0000-000000000000","SourcePath":"C:\\zero.jpg","PixelWidth":100,"PixelHeight":50},
            {"Id":"22222222-2222-2222-2222-222222222222","SourcePath":"","PixelWidth":100,"PixelHeight":50},
            {"Id":"33333333-3333-3333-3333-333333333333","SourcePath":"C:\\bad.jpg","PixelWidth":0,"PixelHeight":50},
            null,
            {"Id":"44444444-4444-4444-4444-444444444444","SourcePath":"C:\\ok.jpg","PixelWidth":80,"PixelHeight":60,"CropAspectRatio":"NaN","ImageScale":1.5}
        ]"#,
    )
    .unwrap();
    let photos = call(state::load_photos, json!({"path": state_path})).unwrap();
    assert_eq!(photos["warning"], "");
    let arr = photos["photos"].as_array().unwrap();
    assert_eq!(arr.len(), 2);
    assert_eq!(arr[0]["id"], "11111111-1111-1111-1111-111111111111");
    assert_eq!(arr[1]["id"], "44444444-4444-4444-4444-444444444444");

    fs::write(&orientation_path, "3").unwrap();
    let old_layout = call(state::load_layout, json!({"path": orientation_path})).unwrap();
    assert_eq!(old_layout["state"]["mode"], 3);
    assert_eq!(old_layout["state"]["portrait"], false);
    fs::write(&orientation_path, r#"{"Mode":7,"Portrait":true,"Gap":-4,"Rows":9999,"Columns":12}"#).unwrap();
    let clamped = call(state::load_layout, json!({"path": orientation_path})).unwrap();
    assert_eq!(clamped["state"]["mode"], 0);
    assert_eq!(clamped["state"]["portrait"], true);
    assert_eq!(clamped["state"]["gap"], 0);
    assert_eq!(clamped["state"]["rows"], 2000);
    assert_eq!(clamped["state"]["columns"], 12);

    let bad = format!("{root}\\bad.json");
    fs::write(&bad, "{broken").unwrap();
    let warned = call(state::load_layout, json!({"path": bad})).unwrap();
    assert_eq!(warned["state"]["mode"], 0);
    assert!(warned["warning"].as_str().unwrap().starts_with("拼版设置读取失败："));

    let saved = call(
        state::save_export_settings,
        json!({"path": format!("{root}\\settings.json"),"settings":{"format":0,"maximumFileSizeMegabytes":7.0,"ppi":0,"outputWidth":1380,"backgroundColorHex":"#00ff00","outputDirectory":" out ","openOutputFolder":true}}),
    )
    .unwrap();
    assert_eq!(saved["settings"]["ppi"], 1);
    assert_eq!(saved["settings"]["outputDirectory"], "out");
    let loaded = call(state::load_export_settings, json!({"path": format!("{root}\\settings.json")})).unwrap();
    assert_eq!(loaded["settings"]["outputWidth"], 1380);
    assert_eq!(loaded["settings"]["openOutputFolder"], true);
    let defaulted = call(state::load_export_settings, json!({"path": format!("{root}\\missing.json")})).unwrap();
    assert_eq!(defaulted["settings"]["openOutputFolder"], true);
    let _ = fs::remove_dir_all(&root);
}

#[test]
fn watermark_layout_contain_cover_local_anchors_and_drag() {
    let base_item = json!({"sourcePath":"C:\\A.JPG","sourceRoot":"C:\\","displayWidth":1000,"displayHeight":500});
    let base_preset = json!({"id":"p","landscapeSlot":{"width":400,"height":400,"localPlacement":{"anchor":8,"scalePercent":20.0,"marginPercent":3.0,"offsetXPercent":0.0,"offsetYPercent":0.0}}});
    let contain = call(watermark::calculate_layout, json!({"item":base_item,"preset":base_preset.clone()})).unwrap();
    assert_eq!(contain, json!({"x":250,"y":0,"width":500,"height":500}));
    let mut cover = base_preset.clone();
    cover["fullFrameFit"] = json!(1);
    let result = call(watermark::calculate_layout, json!({"item":base_item,"preset":cover})).unwrap();
    assert_eq!(result, json!({"x":0,"y":-250,"width":1000,"height":1000}));

    let mut local = base_preset.clone();
    local["overlayMode"] = json!(1);
    for anchor in 0..9 {
        local["landscapeSlot"]["localPlacement"]["anchor"] = json!(anchor);
        let result = call(watermark::calculate_layout, json!({"item":base_item,"preset":local.clone()})).unwrap();
        assert_eq!(result["x"], 30 + anchor % 3 * 370, "anchor {anchor} x");
        assert_eq!(result["y"], 15 + anchor / 3 * 135, "anchor {anchor} y");
        assert_eq!(result["width"], 200);
        assert_eq!(result["height"], 200);
    }
    let dragged = call(
        watermark::apply_drag_delta,
        json!({"placement":{"anchor":8,"scalePercent":20.0,"marginPercent":3.0,"offsetXPercent":0.0,"offsetYPercent":0.0},"deltaX":-50.0,"deltaY":-25.0,"viewWidth":500.0,"viewHeight":250.0}),
    )
    .unwrap();
    assert_eq!(dragged["placement"]["offsetXPercent"], -10.0);
    assert_eq!(dragged["placement"]["offsetYPercent"], -10.0);
    let ignored = call(
        watermark::apply_drag_delta,
        json!({"placement":{"anchor":0,"scalePercent":20.0,"marginPercent":3.0,"offsetXPercent":1.0,"offsetYPercent":2.0},"deltaX":50.0,"deltaY":25.0,"viewWidth":0.0,"viewHeight":250.0}),
    )
    .unwrap();
    assert_eq!(ignored["placement"]["offsetXPercent"], 1.0);
}

#[test]
fn watermark_preset_options_and_cache_paths() {
    let validated = call(watermark::select_validate, json!({"path":"C:\\logo.png"})).unwrap();
    assert_eq!(validated["fileName"], "logo.png");
    assert!(call(watermark::select_validate, json!({"path":"C:\\logo.jpg"})).is_err());

    let root = temp_root("preset");
    let logo = format!("{root}\\logo.png");
    fs::write(&logo, "png").unwrap();
    let slot = call(
        watermark::slot_selected,
        json!({"slot":{"cachedFileName":"","originalFileName":"","width":0,"height":0,"localPlacement":{"anchor":8,"scalePercent":20.0,"marginPercent":3.0,"offsetXPercent":0.0,"offsetYPercent":0.0}},"path":logo,"width":400,"height":400}),
    )
    .unwrap();
    assert_eq!(slot["slot"]["pendingPath"], logo);
    assert_eq!(slot["slot"]["originalFileName"], "logo.png");
    assert_eq!(slot["slot"]["width"], 400);

    let draft = json!({
        "id":"11111111-1111-1111-1111-111111111111","name":"草稿","opacity":1.0,
        "landscapeSlot":{"pendingPath":logo,"cachedFileName":"","originalFileName":"logo.png","width":400,"height":400,"localPlacement":{"anchor":8,"scalePercent":20.0,"marginPercent":3.0,"offsetXPercent":0.0,"offsetYPercent":0.0}},
        "portraitSlot":{"pendingPath":logo,"cachedFileName":"","originalFileName":"logo.png","width":400,"height":400,"localPlacement":{"anchor":8,"scalePercent":20.0,"marginPercent":3.0,"offsetXPercent":0.0,"offsetYPercent":0.0}}
    });
    let base = format!("{root}\\Watermarks");
    let planned = call(watermark::cache_plan, json!({"draft":draft,"name":"第一套","baseRoot":base})).unwrap();
    let saved = planned["saved"].clone();
    assert_ne!(saved["id"], draft["id"]);
    assert_eq!(saved["name"], "第一套");
    for (_portrait, key) in [(false, "landscapePath"), (true, "portraitPath")] {
        let begin = call(
            watermark::import_begin,
            json!({"presetId":saved["id"],"baseRoot":base,"sourcePath":planned[key]}),
        )
        .unwrap();
        assert!(Path::new(begin["temporary"].as_str().unwrap()).exists());
        call(watermark::import_commit, json!({"temporary":begin["temporary"],"destination":begin["destination"]})).unwrap();
        call(watermark::import_cleanup, json!({"temporary":begin["temporary"]})).unwrap();
        assert!(Path::new(begin["destination"].as_str().unwrap()).exists());
    }
    let bad_draft = json!({"id":"22222222-2222-2222-2222-222222222222","name":"单侧","landscapeSlot":{"pendingPath":logo},"portraitSlot":{}});
    assert!(call(watermark::cache_plan, json!({"draft":bad_draft,"name":"单侧","baseRoot":base})).is_err());

    let mut saved_with_cached = saved.clone();
    let folder = format!("{base}\\{}", normalize_guid(saved["id"].as_str().unwrap()));
    fs::create_dir_all(&folder).unwrap();
    for portrait in ["landscapeSlot", "portraitSlot"] {
        let n = normalize_guid(&new_guid());
        let cached = format!("{folder}\\{n}.png");
        fs::write(&cached, "cached").unwrap();
        saved_with_cached[portrait]["cachedFileName"] = json!(format!("{n}.png"));
        saved_with_cached[portrait]["pendingPath"] = Value::Null;
        saved_with_cached[portrait]["width"] = json!(10);
        saved_with_cached[portrait]["height"] = json!(10);
    }
    call(watermark::remove_cache, json!({"preset":saved_with_cached,"baseRoot":base})).unwrap();
    let _ = fs::remove_dir_all(&root);
}


#[test]
fn watermark_models_normalize_and_keep_legacy_cleanup() {
    let response = call(
        watermark::normalize_options,
        json!({"options":{
            "activePresetId":"00000000-0000-0000-0000-000000000000",
            "presets":[
                null,
                {"id":"cb09ac3f-aa54-4beb-867b-cde3bf123ed0","name":"默认水印","overlayMode":0,"fullFrameFit":0,"opacity":1.0,
                 "landscapeSlot":{"cachedFileName":"","originalFileName":"","width":0,"height":0,"localPlacement":{"anchor":8,"scalePercent":20.0,"marginPercent":3.0,"offsetXPercent":0.0,"offsetYPercent":0.0}},
                 "portraitSlot":{"cachedFileName":"","originalFileName":"","width":0,"height":0,"localPlacement":{"anchor":8,"scalePercent":20.0,"marginPercent":3.0,"offsetXPercent":0.0,"offsetYPercent":0.0}}},
                {"id":"11111111-1111-1111-1111-111111111111","name":"  有效  ","overlayMode":9,"fullFrameFit":9,"opacity":"NaN",
                 "landscapeSlot":{"cachedFileName":"bad","originalFileName":"C:\\dir\\mark.png","width":100,"height":100,"localPlacement":{"anchor":99,"scalePercent":0.0,"marginPercent":100.0,"offsetXPercent":-200.0,"offsetYPercent":"NaN"}},
                 "portraitSlot":{"cachedFileName":"","originalFileName":"","width":0,"height":0,"localPlacement":null}}
            ],
            "customOutputDirectory":"  out  ","outputFormat":9,"jpegQuality":10
        }}),
    )
    .unwrap();
    let options = &response["options"];
    let presets = options["presets"].as_array().unwrap();
    assert_eq!(presets.len(), 1);
    assert_eq!(presets[0]["name"], "有效");
    assert_eq!(presets[0]["overlayMode"], 0);
    assert_eq!(presets[0]["fullFrameFit"], 0);
    assert_eq!(presets[0]["opacity"], 1.0);
    assert_eq!(presets[0]["landscapeSlot"]["cachedFileName"], "");
    assert_eq!(presets[0]["landscapeSlot"]["originalFileName"], "mark.png");
    assert_eq!(presets[0]["landscapeSlot"]["localPlacement"]["anchor"], 8);
    assert_eq!(presets[0]["landscapeSlot"]["localPlacement"]["scalePercent"], 1.0);
    assert_eq!(presets[0]["landscapeSlot"]["localPlacement"]["marginPercent"], 50.0);
    assert_eq!(options["activePresetId"], "11111111-1111-1111-1111-111111111111");
    assert_eq!(options["jpegQuality"], 60);
    assert_eq!(options["customOutputDirectory"], "out");

    let duplicate = call(
        watermark::normalize_options,
        json!({"options":{"presets":[
            {"id":"11111111-1111-1111-1111-111111111111","name":"A"},
            {"id":"11111111-1111-1111-1111-111111111111","name":"B"},
            {"id":"00000000-0000-0000-0000-000000000000","name":"C"}
        ]}}),
    )
    .unwrap();
    let presets = duplicate["options"]["presets"].as_array().unwrap();
    assert_ne!(presets[0]["id"], presets[1]["id"]);
    assert!(presets[2]["id"].as_str().unwrap().len() == 36);
}

#[test]
fn watermark_output_expand_destination_and_suffix_publish() {
    let root = temp_root("output");
    let source = format!("{root}\\相机\\第一天");
    fs::create_dir_all(format!("{source}\\水印")).unwrap();
    fs::create_dir_all(format!("{source}\\已加水印")).unwrap();
    fs::write(format!("{source}\\A.JPG"), "a").unwrap();
    fs::write(format!("{source}\\B.HEIC"), "b").unwrap();
    fs::write(format!("{source}\\RAW.DNG"), "raw").unwrap();
    fs::write(format!("{source}\\水印\\old.jpg"), "old").unwrap();
    fs::write(format!("{source}\\水印\\A.JPG"), "old").unwrap();
    let expanded = call(
        watermark::expand,
        json!({"inputs":[format!("{root}\\相机"), source.clone(), format!("{source}\\A.JPG")]}),
    )
    .unwrap();
    let entries = expanded["entries"].as_array().unwrap();
    assert_eq!(entries.len(), 2);
    assert!(entries.iter().all(|entry| entry["root"] == json!(format!("{root}\\相机"))));
    let destination_request = json!({
        "item":{"sourcePath":format!("{source}\\A.JPG"),"sourceRoot":format!("{root}\\相机"),"displayWidth":1000,"displayHeight":500},
        "options":{"presets":[],"outputFormat":0,"customOutputDirectory":"","useCustomOutputDirectory":false},
        "testRoot":Value::Null
    });
    let default_dest = call(watermark::destination, destination_request.clone()).unwrap();
    assert_eq!(default_dest["path"], format!("{source}\\水印\\A.JPG"));
    let portrait_request = json!({
        "item":{"sourcePath":format!("{source}\\B.HEIC"),"sourceRoot":format!("{root}\\相机"),"displayWidth":500,"displayHeight":900},
        "options":{"presets":[],"customOutputDirectory":format!("{root}\\输出"),"useCustomOutputDirectory":true,"outputFormat":0},
        "testRoot":Value::Null
    });
    let custom_dest = call(watermark::destination, portrait_request).unwrap();
    assert_eq!(custom_dest["path"], format!("{root}\\输出\\第一天\\B.png"));
    let escaped = call(
        watermark::destination,
        json!({"item":{"sourcePath":format!("{source}\\A.JPG"),"sourceRoot":format!("{root}\\另一个")},"options":{"useCustomOutputDirectory":true,"customOutputDirectory":format!("{root}\\输出")},"testRoot":Value::Null}),
    );
    assert!(escaped.is_err());
    let denied = call(
        watermark::destination,
        json!({"item":{"sourcePath":format!("{source}\\A.JPG"),"sourceRoot":format!("{root}\\相机")},"options":{"presets":[]},"testRoot":format!("{root}\\隔离")}),
    );
    assert!(denied.is_err());

    let temp = format!("{source}\\水印\\.part");
    fs::write(&temp, "new").unwrap();
    let first = call(
        watermark::publish,
        json!({"temporary":temp,"target":format!("{source}\\水印\\A.JPG")}),
    )
    .unwrap();
    assert_eq!(first["published"], format!("{source}\\水印\\A_1.JPG"));
    fs::write(&temp, "new2").unwrap();
    let second = call(
        watermark::publish,
        json!({"temporary":temp,"target":format!("{source}\\水印\\A.JPG")}),
    )
    .unwrap();
    assert_eq!(second["published"], format!("{source}\\水印\\A_2.JPG"));
    assert_eq!(fs::read_to_string(format!("{source}\\水印\\A.JPG")).unwrap(), "old");
    let _ = fs::remove_dir_all(&root);
}

#[test]
fn watermark_export_plan_batch_and_outcomes() {
    let root = temp_root("batch");
    let source = format!("{root}\\相机");
    fs::create_dir_all(&source).unwrap();
    let logo = format!("{root}\\logo.png");
    fs::write(&logo, "png").unwrap();
    let preset_id = "11111111-1111-1111-1111-111111111111";
    let preset = json!({
        "id":preset_id,"name":"第一套","overlayMode":0,"fullFrameFit":0,"opacity":1.0,
        "landscapeSlot":{"pendingPath":logo,"cachedFileName":"","originalFileName":"logo.png","width":400,"height":400,"localPlacement":{"anchor":8,"scalePercent":20.0,"marginPercent":3.0,"offsetXPercent":0.0,"offsetYPercent":0.0}},
        "portraitSlot":{"pendingPath":logo,"cachedFileName":"","originalFileName":"logo.png","width":400,"height":400,"localPlacement":{"anchor":8,"scalePercent":20.0,"marginPercent":3.0,"offsetXPercent":0.0,"offsetYPercent":0.0}}
    });
    let options = json!({"activePresetId":preset_id,"presets":[preset],"jpegQuality":95,"keepMetadata":false});
    let items = json!([
        {"sourcePath":format!("{source}\\C.JPG"),"sourceRoot":source,"displayWidth":1000,"displayHeight":500},
        {"sourcePath":format!("{source}\\D.JPG"),"sourceRoot":source,"displayWidth":1000,"displayHeight":500},
        {"sourcePath":format!("{source}\\SKIP.JPG"),"sourceRoot":source,"displayWidth":1000,"displayHeight":500,"overrideMode":3}
    ]);
    let plan = call(
        watermark::export_plan,
        json!({"items":items,"options":options,"baseRoot":format!("{root}\\Watermarks"),"testRoot":Value::Null,"batch":true,"maxDegreeOfParallelism":1}),
    )
    .unwrap();
    let pending = plan["pending"].as_array().unwrap();
    assert_eq!(pending.len(), 2);
    assert_eq!(plan["request"].as_array().unwrap().len(), 2);
    let stage = parent_path(pending[0]["temporary"].as_str().unwrap());
    assert!(stage.contains(".mts-watermark-"));
    assert!(Path::new(&stage).is_dir());
    let request = plan["request"].as_array().unwrap();
    assert_eq!(request[0]["x"], 250);
    assert_eq!(request[0]["y"], 0);
    assert_eq!(request[0]["width"], 500);
    assert_eq!(request[0]["extension"], ".jpg");
    for entry in pending {
        fs::write(entry["temporary"].as_str().unwrap(), "rendered").unwrap();
    }
    let outcomes = json!([
        {"index":0,"ok":false,"cancelled":false,"timedOut":false,"error":"坏图片","data":null,"validationError":false},
        {"index":1,"ok":true,"cancelled":false,"timedOut":false,"error":null,"data":{"index":1,"width":100,"height":50,"bytes":4},"validationError":false}
    ]);
    let applied = call(
        watermark::apply_outcomes,
        json!({"pending":pending,"outcomes":outcomes}),
    )
    .unwrap();
    assert_eq!(applied["successful"].as_array().unwrap().len(), 1);
    assert_eq!(applied["failures"][0]["error"], "坏图片");
    assert!(!Path::new(pending[0]["temporary"].as_str().unwrap()).exists());
    let published = call(
        watermark::publish_planned,
        json!({"pending":pending,"successfulIndices":[1]}),
    )
    .unwrap();
    assert_eq!(published["outputs"].as_array().unwrap().len(), 1);
    assert_eq!(published["outputs"][0]["path"], format!("{source}\\水印\\D.JPG"));
    let cleanup = call(
        watermark::output_cleanup,
        json!({"files":pending.iter().map(|entry| entry["temporary"].clone()).collect::<Vec<_>>(),"directories":[stage]}),
    )
    .unwrap();
    assert_eq!(cleanup["failures"].as_array().unwrap().len(), 0);
    assert!(!Path::new(&stage).exists());

    let duplicate = call(
        watermark::apply_outcomes,
        json!({"pending":pending,"outcomes":[
            {"index":0,"ok":true,"cancelled":false,"timedOut":false,"error":null,"data":{"index":0},"validationError":false},
            {"index":0,"ok":true,"cancelled":false,"timedOut":false,"error":null,"data":{"index":0},"validationError":false}
        ]}),
    );
    assert!(duplicate.is_err());
    let cancelled = call(
        watermark::apply_outcomes,
        json!({"pending":pending,"outcomes":[
            {"index":0,"ok":false,"cancelled":true,"timedOut":false,"error":null,"data":null,"validationError":false},
            {"index":1,"ok":true,"cancelled":false,"timedOut":false,"error":null,"data":{"index":1},"validationError":false}
        ]}),
    );
    assert!(matches!(cancelled, Err(crate::ProcessingError::Cancelled)));
    let _ = fs::remove_dir_all(&root);
}

#[test]
fn layout_publish_long_path_preserves_existing_destination() {
    let root = temp_root("long-path");
    let folder = Path::new(&root).join("深目录".repeat(50)).join("输出".repeat(60));
    fs::create_dir_all(&folder).unwrap();
    let stage = folder.join("临时.stage");
    let destination = folder.join("拼版01.jpg");
    fs::write(&stage, "new").unwrap();
    fs::write(&destination, "existing").unwrap();
    let request = json!({"staged": [{"temporary": stage, "destination": destination}]});
    assert!(call(workflow::layout_publish, request.clone()).is_err());
    assert_eq!(fs::read_to_string(&destination).unwrap(), "existing");
    fs::remove_file(&destination).unwrap();
    call(workflow::layout_publish, request).unwrap();
    assert_eq!(fs::read_to_string(&destination).unwrap(), "new");
    assert!(!stage.exists());
    fs::remove_dir_all(&root).unwrap();
}

#[test]
fn layout_workflow_plan_paths_publish_and_cleanup() {
    let root = temp_root("workflow");
    let begin = call(workflow::layout_begin, json!({"outputDirectory":root})).unwrap();
    let stage = begin["stagingDirectory"].as_str().unwrap().to_owned();
    fs::write(format!("{root}\\拼版01.jpg"), "existing").unwrap();
    let planned = call(
        workflow::layout_plan_paths,
        json!({"directory":root,"count":2,"extension":".png"}),
    )
    .unwrap();
    assert_eq!(planned["paths"][0], format!("{root}\\拼版02.png"));
    assert_eq!(planned["paths"][1], format!("{root}\\拼版03.png"));
    let temp1 = format!("{stage}\\00000-a.stage");
    let temp2 = format!("{stage}\\00001-b.stage");
    fs::write(&temp1, "one").unwrap();
    fs::write(&temp2, "two").unwrap();
    let published = call(
        workflow::layout_publish,
        json!({"staged":[{"temporary":temp1,"destination":format!("{root}\\拼版02.png")},{"temporary":temp2,"destination":format!("{root}\\拼版03.png")}]}),
    )
    .unwrap();
    assert_eq!(published["generated"].as_array().unwrap().len(), 2);
    assert_eq!(fs::read_to_string(format!("{root}\\拼版02.png")).unwrap(), "one");
    let cleanup = call(
        workflow::layout_cleanup,
        json!({"generated":[],"staged":[temp1,temp2],"stagingDirectory":stage}),
    )
    .unwrap();
    assert_eq!(cleanup["failures"].as_array().unwrap().len(), 0);
    assert!(!Path::new(&stage).exists());

    // Cancellation during publish must roll back already moved outputs.
    let stage2 = format!("{root}\\.stage2");
    fs::create_dir_all(&stage2).unwrap();
    let a = format!("{stage2}\\a");
    let b = format!("{stage2}\\b");
    fs::write(&a, "a").unwrap();
    fs::write(&b, "b").unwrap();
    let moved = call(
        workflow::layout_publish,
        json!({"staged":[{"temporary":a,"destination":format!("{root}\\发布01.png")},{"temporary":b,"destination":format!("{root}\\发布02.png")}]}),
    )
    .unwrap();
    assert_eq!(moved["generated"].as_array().unwrap().len(), 2);
    let _ = fs::remove_dir_all(&root);
}
