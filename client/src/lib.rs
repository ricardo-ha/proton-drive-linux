//! Talks to the sync service through its control socket, and tells users what is going on in plain words.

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
    pub update_available: Option<String>,
    /// Proton no longer accepts this version.
    pub update_required: bool,
    pub update_check: bool,
    pub user: Option<String>,
    pub email: Option<String>,
    pub used_space: i64,
    pub max_space: i64,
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

#[derive(Clone, Debug, Default, Deserialize, PartialEq)]
#[serde(default)]
pub struct Active {
    pub name: String,
    pub path: String,
    pub upload: bool,
    pub ratio: f32,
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
    /// Where the change was applied: "cloud" or "local".
    pub target: String,
    pub path: String,
}

/// Where the service keeps its data. It exists once the service has run for the first time.
pub fn data_folder() -> PathBuf {
    let var = |name| std::env::var_os(name).filter(|v| !v.is_empty()).map(PathBuf::from);
    var("PROTON_DRIVE_LINUX_DATA").unwrap_or_else(|| {
        var("XDG_DATA_HOME")
            .unwrap_or_else(|| var("HOME").unwrap_or_default().join(".local/share"))
            .join("proton-drive-linux")
    })
}

fn request(command: &str, args: &[&str]) -> Result<String, Error> {
    let mut stream = UnixStream::connect(data_folder().join("control.sock"))?;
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

/// Runs a command and returns its answer.
pub fn call(command: &str, args: &[&str]) -> Result<serde_json::Value, String> {
    let reply = request(command, args).map_err(|_| "The sync service is not running".to_string())?;
    let value: serde_json::Value = serde_json::from_str(&reply).map_err(|_| "Unexpected answer from the sync service".to_string())?;
    match value.get("error").or_else(|| value.get("Error")).and_then(|e| e.as_str()) {
        Some(error) => Err(error.to_string()),
        None => Ok(value),
    }
}

/// Starts signing in and returns the address to open in the browser.
pub fn sign_in() -> Result<Option<String>, String> {
    Ok(call("login", &[])?.get("url").and_then(|u| u.as_str()).map(String::from))
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Health {
    Ok,
    Busy,
    Paused,
    Problem,
    Offline,
}

pub const RELEASES_PAGE: &str = "https://github.com/ricardo-ha/proton-drive-linux/releases/latest";

/// The most important thing to tell the user. `None` means that the service is not running.
pub fn summary(status: Option<&Status>) -> (Health, String) {
    let Some(s) = status else { return (Health::Offline, "The sync service is not running".into()) };
    if s.update_required {
        return (Health::Problem, "Update to keep syncing".into());
    }
    if s.session != "Started" {
        let text = if s.session == "SigningIn" { "Waiting for you to sign in" } else { "Not signed in" };
        return (Health::Offline, text.into());
    }
    if s.deletions_blocked {
        return (Health::Problem, "Many deletions are on hold".into());
    }
    if let Some(folder) = s.folders.iter().find(|f| f.error.is_some()) {
        return (Health::Problem, format!("Cannot sync {}", file_name(&folder.path)));
    }
    if s.paused {
        return (Health::Paused, "Paused".into());
    }
    match s.status.as_str() {
        "Offline" => return (Health::Offline, "No connection".into()),
        "AccountError" | "SyncFolderError" | "SignInError" => return (Health::Problem, "There is a problem with your account or folders".into()),
        _ => {}
    }
    match (s.active.as_slice(), s.problems.len()) {
        ([], 0) if s.status == "Synchronized" => (Health::Ok, "Everything is up to date".into()),
        ([], 0) => (Health::Busy, "Checking for changes".into()),
        ([], 1) => (Health::Problem, "1 item could not be synced".into()),
        ([], n) => (Health::Problem, format!("{n} items could not be synced")),
        ([one], _) => (Health::Busy, format!("Syncing {}", one.name)),
        (many, _) => (Health::Busy, format!("Syncing {} items", many.len())),
    }
}

/// Explains the error codes of the engine.
pub fn explain(code: &str) -> &str {
    match code {
        "UnauthorizedAccess" => "You do not have permission to use this file",
        "SharingViolation" => "Another program is using this file",
        "FreeSpaceExceeded" | "InsufficientLocalFreeSpace" => "There is not enough free space",
        "InvalidName" => "This name cannot be used here",
        "DuplicateName" => "There is already something with this name",
        "IntegrityFailure" => "The download was damaged. It will be tried again",
        "TransferAbortedDueToFileChange" | "LastWriteTimeTooRecent" => "The file is still changing. It will be tried again",
        "Offline" | "NetworkError" | "TimedOut" => "The connection failed. It will be tried again",
        "ServerError" | "RateLimited" => "Proton Drive is not answering. It will be tried again",
        "Cancelled" => "On hold",
        "ReadOnlyFile" | "ReadOnlyRoot" => "This item is read-only",
        "LocalFolderDoesNotExist" => "The folder no longer exists on this computer",
        "LocalFileSystemAccessFailed" => "The folder cannot be read",
        "LocalVolumeNotSupported" | "NetworkFolderNotSupported" => "Folders on this kind of disk cannot be synced",
        "DriveAccessFailed" => "Proton Drive cannot be reached",
        "LocalAndRemoteFoldersNotEmpty" => "The folder is not empty",
        _ => "It could not be synced. It will be tried again",
    }
}

pub fn file_name(path: &str) -> &str {
    Path::new(path).file_name().and_then(|n| n.to_str()).unwrap_or(path)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn health(json: &str) -> Health {
        summary(Some(&serde_json::from_str(json).unwrap())).0
    }

    #[test]
    fn shows_the_most_important_state() {
        assert_eq!(summary(None).0, Health::Offline);
        assert_eq!(health(r#"{"session":"SignedOut"}"#), Health::Offline);
        assert_eq!(health(r#"{"session":"Started","status":"Offline","updateRequired":true}"#), Health::Problem);
        assert_eq!(health(r#"{"session":"Started","status":"Synchronized","updateAvailable":"9.0.0"}"#), Health::Ok);
        assert_eq!(health(r#"{"session":"Started","status":"Synchronized"}"#), Health::Ok);
        assert_eq!(health(r#"{"session":"Started","status":"Synchronizing","active":[{"name":"a","ratio":0.3}]}"#), Health::Busy);
        assert_eq!(health(r#"{"session":"Started","status":"Synchronized","problems":[{"path":"/a","error":"x"}]}"#), Health::Problem);
        assert_eq!(health(r#"{"session":"Started","paused":true,"status":"SynchronizationPaused"}"#), Health::Paused);
        assert_eq!(health(r#"{"session":"Started","paused":true,"deletionsBlocked":true}"#), Health::Problem);
    }
}
