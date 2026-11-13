//! Small persisted state: last page and zoom per file
//! (~/.local/state/readerdeck/positions.json) and the signatures folder
//! (~/.local/share/readerdeck/signatures). Flatpak maps both into the sandbox.

use std::fs;
use std::path::{Path, PathBuf};

use gtk::glib;
use serde_json::{Map, Value, json};

const MAX_ENTRIES: usize = 200;

fn positions_file() -> PathBuf {
    // XDG state dir (glib::user_state_dir needs a newer GLib feature level)
    let state = std::env::var_os("XDG_STATE_HOME").map(PathBuf::from).unwrap_or_else(|| glib::home_dir().join(".local/state"));
    state.join("readerdeck").join("positions.json")
}

pub fn signatures_dir() -> PathBuf {
    let d = glib::user_data_dir().join("readerdeck").join("signatures");
    let _ = fs::create_dir_all(&d);
    d
}

fn load() -> Map<String, Value> {
    fs::read_to_string(positions_file()).ok().and_then(|s| serde_json::from_str(&s).ok()).unwrap_or_default()
}

/// (page, zoom) last used for `path`; zoom 0 = fit width.
pub fn position(path: &Path) -> Option<(usize, f64)> {
    let all = load();
    let e = all.get(&path.to_string_lossy().into_owned())?;
    Some((e.get("page")?.as_u64()? as usize, e.get("zoom")?.as_f64()?))
}

pub fn remember(path: &Path, page: usize, zoom: f64) {
    let mut all = load();
    let key = path.to_string_lossy().into_owned();
    all.remove(&key);
    all.insert(key, json!({ "page": page, "zoom": zoom, "t": glib::real_time() }));
    if all.len() > MAX_ENTRIES {
        let mut by_time: Vec<(String, i64)> = all.iter().map(|(k, v)| (k.clone(), v.get("t").and_then(Value::as_i64).unwrap_or(0))).collect();
        by_time.sort_by_key(|e| e.1);
        for (k, _) in by_time.iter().take(all.len() - MAX_ENTRIES) {
            all.remove(k);
        }
    }
    let file = positions_file();
    if let Some(dir) = file.parent() {
        let _ = fs::create_dir_all(dir);
    }
    let _ = fs::write(file, Value::Object(all).to_string());
}
