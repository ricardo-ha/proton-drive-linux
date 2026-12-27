//! Talks to the sync service through its control socket.

use serde::Deserialize;
use std::io::{BufRead, BufReader, Error, Write};
use std::os::unix::net::UnixStream;
use std::path::{Path, PathBuf};
use std::time::Duration;

#[derive(Clone, Debug, Default, Deserialize, PartialEq)]
#[serde(default, rename_all = "camelCase")]
pub struct Status {
    pub status: String,
    pub session: String,
    pub url: Option<String>,
    pub error: Option<String>,
    pub paused: bool,
    pub deletions_blocked: bool,
    pub folders: Vec<Folder>,
    pub active: Vec<Active>,
    pub problems: Vec<Problem>,
    pub recent: Vec<Change>,
}

#[derive(Clone, Debug, Default, Deserialize, PartialEq)]
#[serde(default, rename_all = "camelCase")]
pub struct Folder {
    pub path: String,
    pub my_files: bool,
    pub error: Option<String>,
}

// Progress is left out on purpose: it would redraw the menu continuously.
#[derive(Clone, Debug, Default, Deserialize, PartialEq)]
#[serde(default)]
pub struct Active {
    pub name: String,
}

#[derive(Clone, Debug, Default, Deserialize, PartialEq)]
#[serde(default)]
pub struct Problem {
    pub path: String,
    pub error: String,
}

#[derive(Clone, Debug, Default, Deserialize, PartialEq)]
#[serde(default)]
pub struct Change {
    pub time: String,
    pub action: String,
    pub path: String,
}

fn socket_path() -> PathBuf {
    let var = |name| std::env::var_os(name).filter(|v| !v.is_empty()).map(PathBuf::from);
    var("DRIVE_LINUX_DATA")
        .unwrap_or_else(|| {
            var("XDG_DATA_HOME")
                .unwrap_or_else(|| var("HOME").unwrap_or_default().join(".local/share"))
                .join("drive-linux")
        })
        .join("control.sock")
}

fn request(command: &str, args: &[&str]) -> Result<String, Error> {
    let mut stream = UnixStream::connect(socket_path())?;
    stream.set_read_timeout(Some(Duration::from_secs(30)))?;
    stream.set_write_timeout(Some(Duration::from_secs(5)))?;
    writeln!(stream, "{}", serde_json::json!({ "Cmd": command, "Args": args }))?;
    let mut reply = String::new();
    BufReader::new(stream).read_line(&mut reply)?;
    Ok(reply)
}

/// `None` when the service is not running or does not answer.
pub fn status() -> Option<Status> {
    serde_json::from_str(&request("status", &[]).ok()?).ok()
}

/// Runs a command and returns the resulting status, if it reports one.
pub fn run(command: &str, args: &[&str]) -> Result<Status, String> {
    let reply = request(command, args).map_err(|_| "The sync service is not running".to_string())?;
    let status: Status = serde_json::from_str(&reply).map_err(|_| "Unexpected answer from the sync service".to_string())?;
    match status.error.clone() {
        Some(error) => Err(error),
        None => Ok(status),
    }
}

pub fn file_name(path: &str) -> &str {
    Path::new(path).file_name().and_then(|n| n.to_str()).unwrap_or(path)
}
