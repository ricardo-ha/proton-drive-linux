//! Things that are asked of the desktop.

use std::path::Path;
use std::process::{Command, Stdio};

fn run(program: &str, args: &[&str]) -> bool {
    let status = Command::new(program).args(args).stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null()).status();
    status.is_ok_and(|s| s.success())
}

pub fn open(target: &str) -> Result<(), String> {
    if run("xdg-open", &[target]) { Ok(()) } else { Err("Your desktop could not open it".into()) }
}

/// Opens the closest folder that still exists: the item may have been moved or deleted.
pub fn open_parent(path: &str) -> Result<(), String> {
    match Path::new(path).ancestors().skip(1).find(|p| p.is_dir()).and_then(Path::to_str) {
        Some(folder) => open(folder),
        None => Err("That folder no longer exists".into()),
    }
}

pub fn systemctl(args: &[&str]) -> Result<(), String> {
    let args: Vec<&str> = ["--user"].iter().chain(args).copied().collect();
    if run("systemctl", &args) { Ok(()) } else { Err("The system did not accept the change".into()) }
}

pub fn is_enabled(unit: &str) -> bool {
    run("systemctl", &["--user", "--quiet", "is-enabled", unit])
}
