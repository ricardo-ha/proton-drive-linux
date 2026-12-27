//! Status icon for Drive Linux. It works with any bar or desktop that shows StatusNotifierItem icons.

mod icon;
mod service;

use ksni::blocking::TrayMethods;
use ksni::menu::{StandardItem, Submenu};
use ksni::{Icon, MenuItem, ToolTip, Tray};
use service::{Status, file_name};
use std::path::Path;
use std::process::{Command, Stdio};
use std::thread;
use std::time::Duration;

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Health {
    Ok,
    Busy,
    Paused,
    Problem,
    Offline,
}

/// What the icon shows. `None` means that the service is not running.
#[derive(Default, PartialEq)]
struct App(Option<Status>);

impl App {
    fn summary(&self) -> (Health, String) {
        let Some(s) = &self.0 else { return (Health::Offline, "The sync service is not running".into()) };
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
}

impl Tray for App {
    fn id(&self) -> String {
        "drive-linux".into()
    }

    fn title(&self) -> String {
        "Drive Linux".into()
    }

    fn icon_pixmap(&self) -> Vec<Icon> {
        icon::all(self.summary().0)
    }

    fn tool_tip(&self) -> ToolTip {
        ToolTip { title: "Drive Linux".into(), description: escape(&self.summary().1), ..Default::default() }
    }

    fn activate(&mut self, _x: i32, _y: i32, token: Option<String>) {
        let folders = self.0.iter().flat_map(|s| &s.folders);
        if let Some(folder) = folders.max_by_key(|f| f.my_files) {
            open(&folder.path, token);
        }
    }

    fn menu(&self) -> Vec<MenuItem<Self>> {
        let mut menu = vec![label(self.summary().1), MenuItem::Separator];
        let Some(s) = &self.0 else {
            menu.push(item("Start the service", |_| spawn("systemctl", &["--user", "start", "drive-linux"], None)));
            return finish(menu);
        };
        if s.session != "Started" {
            menu.push(item("Sign in…", sign_in));
            return finish(menu);
        }

        if s.deletions_blocked {
            menu.push(label("To decide, run in a terminal: drive-linux deletions".into()));
            menu.push(MenuItem::Separator);
        }
        for folder in &s.folders {
            let path = folder.path.clone();
            menu.push(item(format!("Open {}", file_name(&path)), move |token| open(&path, token)));
        }
        menu.push(item("Add folder…", add_folder));
        menu.push(MenuItem::Separator);

        if !s.problems.is_empty() {
            let rows = s.problems.iter().take(15).map(|p| (format!("{}: {}", file_name(&p.path), p.error), p.path.clone()));
            menu.push(submenu("Not synced", rows));
        }
        if !s.recent.is_empty() {
            let rows = s.recent.iter().rev().take(15).map(|c| (format!("{}  {}  {}", c.time, c.action, file_name(&c.path)), c.path.clone()));
            menu.push(submenu("Recent changes", rows));
        }
        menu.push(if s.paused { item("Resume syncing", |_| command("resume", &[])) } else { item("Pause syncing", |_| command("pause", &[])) });
        finish(menu)
    }
}

fn finish(mut menu: Vec<MenuItem<App>>) -> Vec<MenuItem<App>> {
    menu.push(MenuItem::Separator);
    menu.push(item("Hide this icon", |_| std::process::exit(0)));
    menu
}

/// Underscores mark keyboard shortcuts in menus, so they have to be doubled.
fn text(value: impl Into<String>) -> String {
    let value = value.into().replace('_', "__");
    if value.chars().count() > 70 { value.chars().take(69).chain(['…']).collect() } else { value }
}

/// Tooltips accept markup, and file names can contain anything.
fn escape(value: &str) -> String {
    value.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;")
}

fn label(value: String) -> MenuItem<App> {
    StandardItem { label: text(value), enabled: false, ..Default::default() }.into()
}

/// Actions run on their own thread, so that the menu never freezes.
fn item(name: impl Into<String>, action: impl Fn(Option<String>) + Clone + Send + 'static) -> MenuItem<App> {
    let activate = Box::new(move |_: &mut App, token: Option<String>| {
        let action = action.clone();
        thread::spawn(move || action(token));
    });
    StandardItem { label: text(name), activate, ..Default::default() }.into()
}

fn submenu(name: &str, rows: impl Iterator<Item = (String, String)>) -> MenuItem<App> {
    let submenu = rows.map(|(name, path)| item(name, move |token| open_parent(&path, token))).collect();
    Submenu { label: name.into(), submenu, ..Default::default() }.into()
}

/// The activation token lets the program bring its window to the front on Wayland.
fn spawn(program: &str, args: &[&str], token: Option<String>) {
    let token = token.map(|t| ("XDG_ACTIVATION_TOKEN", t));
    if let Ok(mut child) = Command::new(program).args(args).envs(token).stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null()).spawn() {
        let _ = child.wait();
    }
}

fn open(target: &str, token: Option<String>) {
    let target = target.to_string();
    thread::spawn(move || spawn("xdg-open", &[&target], token));
}

fn open_parent(path: &str, token: Option<String>) {
    if let Some(folder) = Path::new(path).ancestors().skip(1).find(|p| p.is_dir()).and_then(Path::to_str) {
        open(folder, token);
    }
}

fn notify(message: &str) {
    spawn("notify-send", &["-a", "Drive Linux", "Drive Linux", &escape(message)], None);
}

fn command(name: &str, args: &[&str]) {
    if let Err(error) = service::run(name, args) {
        notify(&error);
    }
}

fn add_folder(_: Option<String>) {
    if let Some(folder) = rfd::FileDialog::new().set_title("Choose a folder to sync with Proton Drive").pick_folder() {
        match folder.to_str() {
            Some(path) => command("add", &[path]),
            None => notify("The folder name is not valid UTF-8"),
        }
    }
}

fn sign_in(token: Option<String>) {
    match service::run("login", &[]) {
        Ok(Status { url: Some(url), .. }) => open(&url, token),
        Ok(_) => {}
        Err(error) => notify(&error),
    }
}

fn main() {
    // Waits for a bar to appear if there is none yet, and survives restarts of the bar.
    let handle = match App(service::status()).assume_sni_available(true).spawn() {
        Ok(handle) => handle,
        Err(error) => {
            eprintln!("Could not create the icon: {error}");
            std::process::exit(1);
        }
    };
    let mut shown = service::status();
    loop {
        thread::sleep(Duration::from_secs(2));
        let current = service::status();
        if current != shown {
            shown.clone_from(&current);
            handle.update(move |app| app.0 = current);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn health(json: &str) -> Health {
        App(Some(serde_json::from_str(json).unwrap())).summary().0
    }

    #[test]
    fn shows_the_most_important_state() {
        assert_eq!(App(None).summary().0, Health::Offline);
        assert_eq!(health(r#"{"session":"SignedOut"}"#), Health::Offline);
        assert_eq!(health(r#"{"session":"Started","status":"Synchronized"}"#), Health::Ok);
        assert_eq!(health(r#"{"session":"Started","status":"Synchronizing","active":[{"name":"a","progress":"3 %"}]}"#), Health::Busy);
        assert_eq!(health(r#"{"session":"Started","status":"Synchronized","problems":[{"path":"/a","error":"x"}]}"#), Health::Problem);
        assert_eq!(health(r#"{"session":"Started","paused":true,"status":"SynchronizationPaused"}"#), Health::Paused);
        assert_eq!(health(r#"{"session":"Started","paused":true,"deletionsBlocked":true}"#), Health::Problem);
    }

    #[test]
    fn names_cannot_break_the_menu_or_the_tooltip() {
        assert_eq!(text("a_b"), "a__b");
        assert_eq!(text("ñ".repeat(100)).chars().count(), 70);
        assert_eq!(escape("<b>&"), "&lt;b&gt;&amp;");
    }
}
