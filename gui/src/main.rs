//! Window for Proton Drive Linux. The sync service does the work: this program only shows its state and sends it commands.

mod instance;
mod system;
mod view;

slint::include_modules!();

use proton_drive_linux_client::{self as service, Status, explain};
use slint::{ComponentHandle, Weak};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

/// Shared by the window and the threads that talk to the service.
#[derive(Clone)]
struct Context {
    window: Weak<AppWindow>,
    /// The user preferred to choose folders later.
    skip_setup: Arc<AtomicBool>,
    shown: Arc<Mutex<Option<(Option<Status>, bool)>>>,
}

impl Context {
    /// Runs something slow away from the window, and shows the error if it fails.
    fn run(&self, action: impl FnOnce(&Context) -> Result<(), String> + Send + 'static) {
        let context = self.clone();
        self.update(|w| w.set_working(true));
        thread::spawn(move || {
            let result = action(&context);
            context.refresh();
            context.update(move |w| {
                w.set_working(false);
                if let Err(message) = result {
                    w.set_message(message.into());
                }
            });
        });
    }

    fn update(&self, change: impl FnOnce(AppWindow) + Send + 'static) {
        let _ = self.window.upgrade_in_event_loop(change);
    }

    /// Reads the state of the service and updates the window only if something changed.
    fn refresh(&self) {
        let status = service::status();
        let skip = self.skip_setup.load(Ordering::Relaxed);
        let mut shown = self.shown.lock().unwrap();
        if shown.as_ref().is_some_and(|(s, k)| *s == status && *k == skip) {
            return;
        }
        *shown = Some((status.clone(), skip));
        self.update(move |w| view::show(&w, status.as_ref(), skip));
    }
}

fn done(command: &str, args: &[&str]) -> Result<(), String> {
    service::call(command, args).map(|_| ())
}

fn my_files_folder() -> Result<String, String> {
    let home = std::env::var("HOME").map_err(|_| "Your home folder could not be found".to_string())?;
    Ok(format!("{home}/ProtonDrive"))
}

fn check_my_files(context: &Context) -> Result<(), String> {
    let folder = my_files_folder()?;
    let result = service::call("my-files-check", &[&folder]);
    let (details, problem) = match result {
        Ok(space) => {
            let size = |name: &str| view::size(space.get(name).and_then(|v| v.as_i64()).unwrap_or(0));
            let details = format!(
                "A folder called ProtonDrive will be created in your home folder, with a copy of all your files.\n\n\
                 Your account uses {} in total and this disk has {} free.\n\n\
                 Changes will pass both ways. If you delete a file in that folder, it will also go to the trash in Proton Drive.",
                size("Used"),
                size("Free")
            );
            (details, String::new())
        }
        Err(error) => (String::new(), error),
    };
    context.update(move |w| {
        w.set_my_files_details(details.into());
        w.set_my_files_problem(problem.into());
        w.set_dialog(Dialog::MyFiles);
    });
    Ok(())
}

fn add_folder() -> Result<(), String> {
    let Some(folder) = rfd::FileDialog::new().set_title("Choose a folder to sync with Proton Drive").pick_folder() else { return Ok(()) };
    let folder = folder.to_str().ok_or("The name of that folder cannot be used")?;
    done("add", &[folder]).map_err(|error| match error.split_once(": ") {
        Some((_, "FolderIncludedByAnAlreadySyncedFolder")) => "That folder is inside one that is already synced".into(),
        Some((_, "FolderIncludesAnAlreadySyncedFolder")) => "That folder contains one that is already synced".into(),
        Some((_, "NonSyncableFolder")) => "That folder belongs to the system and cannot be synced".into(),
        Some((_, code)) => explain(code).to_string(),
        None => error,
    })
}

/// Packages install the service without turning it on, so the first time it is also set to start on login.
fn start_service(context: &Context) -> Result<(), String> {
    if service::data_folder().exists() {
        return system::systemctl(&["start", "proton-drive-linux"]);
    }
    system::systemctl(&["enable", "--now", "proton-drive-linux", "proton-drive-linux-tray"])?;
    show_settings(context);
    Ok(())
}

fn sign_in() -> Result<(), String> {
    match service::sign_in()? {
        Some(url) => system::open(&url),
        None => Ok(()),
    }
}

fn connect(window: &AppWindow, context: &Context) {
    // Connects a callback of the window to something that runs away from it.
    macro_rules! on {
        ($callback:ident, |$c:ident $(, $arg:ident)*| $body:expr) => {{
            let context = context.clone();
            window.$callback(move |$($arg),*| context.run(move |$c| { let _ = $c; $body }));
        }};
    }
    on!(on_start_service, |c| start_service(c));
    on!(on_sign_in, |c| sign_in());
    on!(on_cancel_sign_in, |c| done("login-cancel", &[]));
    on!(on_sign_out, |c| done("logout", &[]));
    on!(on_add_folder, |c| add_folder());
    on!(on_open, |c, path| system::open(&path));
    on!(on_open_parent, |c, path| system::open_parent(&path));
    on!(on_open_web, |c| system::open("https://drive.proton.me"));
    on!(on_get_update, |c| system::open(service::RELEASES_PAGE));
    on!(on_set_update_check, |c, on| done("updates", &[if on { "on" } else { "off" }]));
    on!(on_remove_folder, |c, path| done("remove", &[&path]));
    on!(on_check_my_files, |c| check_my_files(c));
    on!(on_my_files_on, |c| done("my-files-on", &[&my_files_folder()?]));
    on!(on_my_files_off, |c| done("my-files-off", &[]));
    on!(on_accept_deletions, |c| done("deletions-accept", &[]));
    on!(on_set_start_at_login, |c, on| {
        let result = system::systemctl(&[if on { "enable" } else { "disable" }, "proton-drive-linux"]);
        show_settings(c);
        result
    });
    on!(on_set_show_icon, |c, on| {
        let result = system::systemctl(&[if on { "enable" } else { "disable" }, "--now", "proton-drive-linux-tray"]);
        show_settings(c);
        result
    });
    on!(on_restore_deletions, |c| {
        let reply = service::call("my-files-reset", &[])?;
        if let Some(aside) = reply.get("aside").and_then(|a| a.as_str()) {
            let message = format!("Your files are being downloaded again. What was left is in {aside}");
            c.update(move |w| w.set_message(message.into()));
        }
        Ok(())
    });

    let paused = window.as_weak();
    let toggle = context.clone();
    window.on_toggle_pause(move || {
        let command = if paused.upgrade().is_some_and(|w| w.get_paused()) { "resume" } else { "pause" };
        toggle.run(move |_| done(command, &[]));
    });
    let skip = context.clone();
    window.on_skip_setup(move || {
        skip.skip_setup.store(true, Ordering::Relaxed);
        skip.run(|_| Ok(()));
    });
}

fn show_settings(context: &Context) {
    let (login, icon) = (system::is_enabled("proton-drive-linux"), system::is_enabled("proton-drive-linux-tray"));
    context.update(move |w| {
        w.set_start_at_login(login);
        w.set_show_icon(icon);
    });
}

fn main() -> Result<(), slint::PlatformError> {
    // Opening it again brings the existing window back.
    let Some(instance) = instance::claim() else { return Ok(()) };

    let window = AppWindow::new()?;
    // It needs the platform that the window has just chosen, and only counts before the window is shown.
    slint::set_xdg_app_id("proton-drive-linux")?;
    window.set_version(env!("CARGO_PKG_VERSION").into());
    window.set_packaged(std::env::current_exe().is_ok_and(|p| p.starts_with("/usr")));
    let context = Context { window: window.as_weak(), skip_setup: Default::default(), shown: Default::default() };
    connect(&window, &context);

    let raise = context.clone();
    instance.listen(move || raise.update(|w| {
        let _ = w.window().show();
        w.window().set_minimized(false);
    }));
    thread::spawn(move || {
        show_settings(&context);
        loop {
            context.refresh();
            thread::sleep(Duration::from_secs(1));
        }
    });
    window.run()
}
