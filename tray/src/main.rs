//! Status icon for Proton Drive Linux. It works with any bar or desktop that shows StatusNotifierItem icons.

mod icon;

use ksni::blocking::TrayMethods;
use ksni::menu::{StandardItem, Submenu};
use ksni::{Icon, MenuItem, ToolTip, Tray};
use proton_drive_linux_client::{self as service, Health, Status, explain, file_name, summary};
use std::path::Path;
use std::process::{Command, Stdio};
use std::thread;
use std::time::Duration;

/// What the icon shows. `None` means that the service is not running.
#[derive(Default, PartialEq)]
struct App(Option<Status>);

impl App {
    fn new(mut status: Option<Status>) -> Self {
        // The icon does not show progress or space, and they would redraw it continuously.
        if let Some(s) = &mut status {
            s.active.iter_mut().for_each(|a| a.ratio = 0.0);
            s.used_space = 0;
        }
        App(status)
    }

    fn summary(&self) -> (Health, String) {
        summary(self.0.as_ref())
    }
}

impl Tray for App {
    fn id(&self) -> String {
        "proton-drive-linux".into()
    }

    fn title(&self) -> String {
        "Proton Drive Linux".into()
    }

    fn icon_pixmap(&self) -> Vec<Icon> {
        icon::all(self.summary().0)
    }

    fn tool_tip(&self) -> ToolTip {
        ToolTip { title: "Proton Drive Linux".into(), description: escape(&self.summary().1), ..Default::default() }
    }

    fn activate(&mut self, _x: i32, _y: i32, token: Option<String>) {
        thread::spawn(move || open_window(token));
    }

    fn menu(&self) -> Vec<MenuItem<Self>> {
        let mut menu = vec![label(self.summary().1), MenuItem::Separator, item("Open Proton Drive Linux", open_window)];
        let Some(s) = &self.0 else {
            menu.push(item("Start the service", |_| spawn("systemctl", &["--user", "start", "proton-drive-linux"], None)));
            return finish(menu);
        };
        if s.update_required || s.update_available.is_some() {
            let name = s.update_available.as_ref().map_or("Get the new version…".into(), |v| format!("Get version {v}…"));
            menu.push(item(name, |token| open(service::RELEASES_PAGE, token)));
        }
        if s.session != "Started" {
            menu.push(item("Sign in…", sign_in));
            return finish(menu);
        }

        if s.deletions_blocked {
            menu.push(item("Review deletions…", open_window));
        }
        for folder in &s.folders {
            let path = folder.path.clone();
            menu.push(item(format!("Open {}", file_name(&path)), move |token| open(&path, token)));
        }
        menu.push(MenuItem::Separator);

        if !s.problems.is_empty() {
            let rows = s.problems.iter().take(15).map(|p| (format!("{}: {}", file_name(&p.path), explain(&p.error)), p.path.clone()));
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
    spawn("notify-send", &["-a", "Proton Drive Linux", "Proton Drive Linux", &escape(message)], None);
}

fn command(name: &str, args: &[&str]) {
    if let Err(error) = service::call(name, args) {
        notify(&error);
    }
}

fn open_window(token: Option<String>) {
    let program = std::env::current_exe().ok().map(|p| p.with_file_name("proton-drive-linux-gui"));
    if let Some(program) = program.as_deref().and_then(Path::to_str) {
        spawn(program, &[], token);
    }
}

fn sign_in(token: Option<String>) {
    match service::sign_in() {
        Ok(Some(url)) => open(&url, token),
        Ok(None) => {}
        Err(error) => notify(&error),
    }
}

fn main() {
    // Waits for a bar to appear if there is none yet, and survives restarts of the bar.
    let handle = match App::new(service::status()).assume_sni_available(true).spawn() {
        Ok(handle) => handle,
        Err(error) => {
            eprintln!("Could not create the icon: {error}");
            std::process::exit(1);
        }
    };
    let mut shown = App::new(service::status()).0;
    loop {
        thread::sleep(Duration::from_secs(2));
        let current = App::new(service::status()).0;
        if current != shown {
            shown.clone_from(&current);
            handle.update(move |app| app.0 = current);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_cannot_break_the_menu_or_the_tooltip() {
        assert_eq!(text("a_b"), "a__b");
        assert_eq!(text("ñ".repeat(100)).chars().count(), 70);
        assert_eq!(escape("<b>&"), "&lt;b&gt;&amp;");
    }
}
