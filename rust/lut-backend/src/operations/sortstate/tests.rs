use super::error::Err;
use super::json::{parse_json, to_json, J};
use super::manifest;
use super::naming;
use super::paths::{self, Context};
use super::undo;
use super::win;
use crate::Cancellation;
use std::fs;
use std::path::PathBuf;
use std::sync::Mutex;

static TEST_LOCK: Mutex<()> = Mutex::new(());

fn temp_dir(label: &str) -> PathBuf {
    let dir = std::env::temp_dir().join(format!("mt-sortstate-{}-{}", label, win::guid_n()));
    fs::create_dir_all(&dir).unwrap();
    dir
}

#[test]
fn naming_rules_match_contract() {
    assert_eq!(naming::base_name(Some("261207 - 副本")), "261207");
    assert_eq!(naming::base_name(Some(r"C:\素材\花絮 - 副本 (2)\")), "花絮");
    assert_eq!(naming::base_name(Some("2612 - Copy (3)")), "2612");
    assert_eq!(naming::base_name(Some("   ")), "");
    assert_eq!(naming::category_folder(Some("261207"), 3, None, None), "261207方版素材");
    assert_eq!(naming::category_suffix(1, Some("CON"), None), "横版素材");
    assert_eq!(naming::category_suffix(2, None, Some("竖排")), "竖排");
    assert_eq!(naming::extension_folder(Some("261207"), r"C:\a\X.ARW"), "261207arw");
    assert!(naming::is_video_bucket_suffix("任意横版素材", None, None));
    let (ok, normalized, error) = naming::try_normalize(Some("a/b"));
    assert!(!ok && normalized == "a/b" && error.contains("不能包含"));
    let (ok, _, error) = naming::try_normalize(Some("CON.txt"));
    assert!(!ok && error.contains("保留名称"));
    assert_eq!(naming::coerce_folder(Some("CON"), "fallback"), "CON");
    assert_eq!(naming::normalize_folder(None, "横版素材"), "横版素材");
    assert_eq!(naming::normalize_folder(Some("竖排"), "竖版素材"), "竖排");
}

#[test]
fn json_writer_matches_system_text_json_shape() {
    let value = J::obj(vec![
        ("A", J::Str("横+<".to_owned())),
        ("T", J::RawString("2026-12-30T19:00:00.0000000+08:00".to_owned())),
        ("Arr", J::Arr(vec![J::num_i(1), J::Bool(true)])),
    ]);
    let pretty = to_json(&value, true);
    assert!(pretty.contains(r#""A": "\u6A2A\u002B\u003C""#), "{pretty}");
    assert!(pretty.contains("\"T\": \"2026-12-30T19:00:00.0000000+08:00\""), "{pretty}");
    assert!(pretty.contains("\r\n  \"Arr\": [\r\n    1,"), "{pretty}");
    assert!(!pretty.ends_with('\n'));
    let parsed = parse_json(pretty.as_bytes()).unwrap();
    let compact = to_json(&parsed, false);
    assert_eq!(compact, r#"{"A":"\u6A2A\u002B\u003C","T":"2026-12-30T19:00:00.0000000\u002B08:00","Arr":[1,true]}"#);
}

#[test]
fn path_safety_rejects_aliases_and_internal_batches() {
    let temp = temp_dir("paths");
    let root = temp.join("SorterInput");
    fs::create_dir_all(root.join("_orientation_sort_batches")).unwrap();
    fs::write(root.join("a.bin"), b"abc").unwrap();
    let root_text = root.to_string_lossy().into_owned();
    assert!(paths::check_path(&root_text, &root.join("a.bin").to_string_lossy(), false).is_ok());
    let internal = root.join("_orientation_sort_batches").join("a.bin");
    let err = paths::check_path(&root_text, &internal.to_string_lossy(), false).unwrap_err();
    assert!(err.message().contains("内部/批次目录"));
    assert!(paths::check_path(&root_text, &internal.to_string_lossy(), true).is_ok());
    let escaped = temp.join("outside.bin");
    assert!(paths::check_path(&root_text, &escaped.to_string_lossy(), false).is_err());
    assert!(paths::absolute_path(Some(r"\\?\C:\x")).is_err());
    assert!(paths::absolute_path(Some(r"C:\x\a:stream")).is_err());
    assert!(paths::same_path(&root_text.to_uppercase(), &root_text).unwrap());
    let mut ctx = Context { isolated: false, test_root: String::new(), app_data: String::new(), local_app_data: temp.to_string_lossy().into_owned() };
    ctx.app_data = temp.to_string_lossy().into_owned();
    assert!(paths::is_within_test_root(&ctx, &root_text) == false);
    let _ = fs::remove_dir_all(temp);
}

#[test]
fn manifest_protocol_copy_commit_undo_roundtrip() {
    let _guard = TEST_LOCK.lock().unwrap();
    let temp = temp_dir("manifest");
    let state = temp.join("sorter-state");
    let root = temp.join("SorterInput");
    let out = root.join("归类的副本");
    fs::create_dir_all(&root).unwrap();
    let source = root.join("a.bin");
    let target = out.join("a.bin");
    fs::write(&source, b"hello-sortstate").unwrap();
    let old_env = std::env::var("MEDIATOOLS_SORTER_STATE").ok();
    unsafe { std::env::set_var("MEDIATOOLS_SORTER_STATE", &state); }
    let ctx = Context { isolated: false, test_root: String::new(), app_data: temp.to_string_lossy().into_owned(),
        local_app_data: temp.to_string_lossy().into_owned() };
    let root_text = root.to_string_lossy().into_owned();
    let result = (|| -> Result<(), Err> {
        let (id, path, canonical) = manifest::create(&ctx, &root_text)?;
        assert_eq!(canonical, root_text);
        manifest::apply_op(id, "Copy", &source.to_string_lossy(), &target.to_string_lossy())?;
        assert!(target.is_file() && source.is_file());
        manifest::finish(id, true)?;
        manifest::dispose(id)?;
        let loaded = manifest::load_manifest(&ctx, &path)?;
        assert_eq!(loaded.state, "Completed");
        assert_eq!(loaded.entries.len(), 1);
        assert_eq!(loaded.entries[0].kind, "Copy");
        assert_eq!(loaded.entries[0].state, "Applied");
        let cancel = Cancellation { callback: None, context: 0 };
        let begin = undo::begin(&ctx, Some(&path), &cancel);
        assert_eq!(begin.get("owner").and_then(|v| v.as_str()), Some("manifest"), "{}", to_json(&begin, false));
        let session_id = begin.get("sessionId").and_then(|v| v.as_i64()).unwrap() as u64;
        let adv = undo::advance(session_id, &cancel, None, None, None)?;
        assert_eq!(adv.get("done").and_then(|v| v.as_bool()), Some(true), "{}", to_json(&adv, false));
        let done = adv.get("result").unwrap();
        assert_eq!(done.get("success").and_then(|v| v.as_bool()), Some(true));
        assert!(!target.exists() && source.is_file());
        let undone = manifest::load_manifest(&ctx, &path)?;
        assert_eq!(undone.state, "Undone");
        assert_eq!(undone.entries[0].undo_state, "Applied");
        Ok(())
    })();
    unsafe {
        match old_env { Some(v) => std::env::set_var("MEDIATOOLS_SORTER_STATE", v), None => std::env::remove_var("MEDIATOOLS_SORTER_STATE") }
    }
    let _ = fs::remove_dir_all(temp);
    result.unwrap();
}
