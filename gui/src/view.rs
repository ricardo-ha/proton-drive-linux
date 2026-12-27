//! Turns the state of the service into what the window shows.

use crate::{AppWindow, Folder, Item, Page, Tone};
use proton_drive_linux_client::{Health, Status, explain, file_name, summary};
use slint::{ModelRc, SharedString, VecModel};
use std::path::Path;

pub fn size(bytes: i64) -> String {
    let gb = bytes as f64 / 1e9;
    match gb {
        g if g >= 1000.0 => format!("{:.1} TB", g / 1000.0),
        g if g >= 1.0 => format!("{g:.1} GB"),
        g => format!("{:.0} MB", g * 1000.0),
    }
}

/// The folder that contains the item, as people write it.
fn place(path: &str, home: &str) -> String {
    let parent = Path::new(path).parent().and_then(Path::to_str).unwrap_or_default();
    match parent.strip_prefix(home) {
        Some("") => "Home folder".into(),
        Some(rest) if !home.is_empty() && rest.starts_with('/') => format!("~{rest}"),
        _ => parent.into(),
    }
}

fn describe(action: &str, cloud: bool) -> &'static str {
    match (action, cloud) {
        ("Upload", _) => "Uploaded",
        ("Download", _) => "Downloaded",
        ("Create", true) => "Created in Proton Drive",
        ("Create", false) => "Created here",
        ("Rename", _) => "Renamed",
        ("Move", _) => "Moved",
        ("Delete", true) => "Moved to the trash in Proton Drive",
        ("Delete", false) => "Moved to the trash here",
        _ => "Updated",
    }
}

fn page(status: Option<&Status>, skip_setup: bool) -> Page {
    let Some(s) = status else { return Page::Stopped };
    match s.session.as_str() {
        "Started" if s.folders.is_empty() && !skip_setup => Page::Setup,
        "Started" => Page::Main,
        "None" | "Starting" | "Ending" => Page::Loading,
        _ => Page::SignIn,
    }
}

fn model<T: Clone + 'static>(items: impl Iterator<Item = T>) -> ModelRc<T> {
    ModelRc::new(VecModel::from(items.collect::<Vec<_>>()))
}

pub fn show(w: &AppWindow, status: Option<&Status>, skip_setup: bool) {
    let home = std::env::var("HOME").unwrap_or_default();
    let (health, headline) = summary(status);
    w.set_page(page(status, skip_setup));
    w.set_tone(match health {
        Health::Ok => Tone::Ok,
        Health::Busy => Tone::Busy,
        Health::Paused => Tone::Paused,
        Health::Problem => Tone::Problem,
        Health::Offline => Tone::Offline,
    });
    w.set_headline(headline.into());
    let Some(s) = status else { return };

    w.set_update_required(s.update_required);
    w.set_update_version(s.update_available.clone().unwrap_or_default().into());
    w.set_update_check(s.update_check);

    let detail = match health {
        _ if s.update_required => "Proton no longer accepts this version. Your files are safe, but they are not syncing.",
        Health::Ok => "Your files are the same here and in Proton Drive.",
        Health::Busy => "You can keep using your files.",
        Health::Paused => "Changes will wait until you resume.",
        Health::Problem => "Your other files keep syncing.",
        Health::Offline => "Syncing will continue when the connection is back.",
    };
    w.set_detail(detail.into());
    w.set_paused(s.paused);
    w.set_deletions_blocked(s.deletions_blocked);
    w.set_waiting_for_browser(s.session == "SigningIn" && s.url.is_some());
    w.set_has_my_files(s.folders.iter().any(|f| f.my_files));
    w.set_account(s.email.clone().or_else(|| s.user.clone()).unwrap_or_else(|| "Your account".into()).into());
    if s.max_space > 0 {
        w.set_space(format!("{} of {} used", size(s.used_space), size(s.max_space)).into());
        w.set_space_ratio((s.used_space as f64 / s.max_space as f64) as f32);
    }

    let mut folders: Vec<_> = s.folders.iter().collect();
    folders.sort_by_key(|f| (!f.my_files, f.path.clone()));
    w.set_folders(model(folders.into_iter().map(|f| Folder {
        name: file_name(&f.path).into(),
        path: f.path.clone().into(),
        my_files: f.my_files,
        error: f.error.as_deref().map(explain).unwrap_or_default().into(),
    })));

    let item = |path: &str, detail: String, upload: bool, progress: f32| Item {
        name: file_name(path).into(),
        detail: SharedString::from(detail),
        path: path.into(),
        upload,
        progress,
    };
    w.set_problems(model(s.problems.iter().take(100).map(|p| item(&p.path, format!("{} · {}", explain(&p.error), place(&p.path, &home)), false, -1.0))));
    w.set_active(model(s.active.iter().take(10).map(|a| item(&a.path, place(&a.path, &home), a.upload, a.ratio))));
    w.set_changes(model(s.recent.iter().rev().map(|c| {
        let cloud = c.target == "cloud";
        item(&c.path, format!("{} · {} · {}", c.time, describe(&c.action, cloud), place(&c.path, &home)), cloud, -1.0)
    })));
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{Dialog, Section, Theme};
    use slint::platform::software_renderer::{MinimalSoftwareWindow, RepaintBufferType};
    use slint::{ComponentHandle, PhysicalSize, Rgb8Pixel};
    use std::rc::Rc;

    struct Headless(Rc<MinimalSoftwareWindow>);
    impl slint::platform::Platform for Headless {
        fn create_window_adapter(&self) -> Result<Rc<dyn slint::platform::WindowAdapter>, slint::PlatformError> {
            Ok(self.0.clone())
        }
    }

    const BUSY: &str = r#"{"session":"Started","status":"Synchronizing","email":"alex@example.com","usedSpace":20900000000,"maxSpace":500000000000,
        "folders":[{"path":"/home/alex/Documents","myFiles":false},{"path":"/home/alex/ProtonDrive","myFiles":true},{"path":"/home/alex/Old","error":"LocalFolderDoesNotExist"}],
        "active":[{"name":"Holiday video.mp4","path":"/home/alex/ProtonDrive/Videos/Holiday video.mp4","upload":true,"ratio":0.62}],
        "problems":[{"path":"/home/alex/Documents/report.odt","error":"SharingViolation"}],
        "recent":[{"time":"16:02","action":"Upload","target":"cloud","path":"/home/alex/Documents/budget.ods"},{"time":"16:05","action":"Download","target":"local","path":"/home/alex/ProtonDrive/photo.jpg"},{"time":"16:09","action":"Delete","target":"cloud","path":"/home/alex/Documents/a very long file name that does not fit in the row because somebody decided to describe the whole document in it.pdf"}]}"#;
    const CALM: &str = r#"{"session":"Started","status":"Synchronized","updateCheck":true,"updateAvailable":"9.0.0","email":"alex@example.com","usedSpace":20900000000,"maxSpace":500000000000,"deletionsBlocked":true,"folders":[{"path":"/home/alex/Documents"}]}"#;

    #[test]
    fn plain_words() {
        assert_eq!(size(20_900_000_000), "20.9 GB");
        assert_eq!(size(5_000_000), "5 MB");
        assert_eq!(place("/home/alex/a/b", "/home/alex"), "~/a");
        assert_eq!(place("/home/alex/b", "/home/alex"), "Home folder");
        assert_eq!(place("/home/alexander/b", "/home/alex"), "/home/alexander");
    }

    #[test]
    fn the_first_steps_come_in_order() {
        let status = |json| serde_json::from_str::<Status>(json).unwrap();
        assert_eq!(page(None, false), Page::Stopped);
        assert_eq!(page(Some(&status(r#"{"session":"SignedOut"}"#)), false), Page::SignIn);
        assert_eq!(page(Some(&status(r#"{"session":"Started"}"#)), false), Page::Setup);
        assert_eq!(page(Some(&status(r#"{"session":"Started"}"#)), true), Page::Main);
    }

    /// Draws every screen without a desktop. PREVIEW=dir cargo test screens
    #[test]
    fn screens() {
        let surface = MinimalSoftwareWindow::new(RepaintBufferType::NewBuffer);
        slint::platform::set_platform(Box::new(Headless(surface.clone()))).unwrap();
        let w = AppWindow::new().unwrap();
        w.set_version("0.0.0".into());
        w.set_start_at_login(true);
        w.show().unwrap();
        let (width, height) = (920, 640);
        surface.set_size(PhysicalSize::new(width, height));
        let draw = |name: &str| {
            for dark in [false, true] {
                w.global::<Theme>().set_force_dark(dark);
                slint::platform::update_timers_and_animations();
                surface.request_redraw();
                let mut pixels = vec![Rgb8Pixel::default(); (width * height) as usize];
                assert!(surface.draw_if_needed(|r| { r.render(&mut pixels, width as usize); }));
                assert!(pixels.iter().any(|p| *p != pixels[0]), "{name} is empty");
                let Some(dir) = std::env::var_os("PREVIEW") else { continue };
                let mut file = format!("P6\n{width} {height}\n255\n").into_bytes();
                file.extend(pixels.iter().flat_map(|p| [p.r, p.g, p.b]));
                std::fs::write(Path::new(&dir).join(format!("{name}-{}.ppm", if dark { "dark" } else { "light" })), file).unwrap();
            }
        };
        let show = |json: &str| show(&w, Some(&serde_json::from_str(json).unwrap()), false);

        show(r#"{"session":"SignedOut"}"#);
        draw("sign-in");
        show(r#"{"session":"Started","status":"Synchronized"}"#);
        draw("setup");
        show(BUSY);
        draw("home");
        w.set_section(Section::Activity);
        draw("activity");
        w.set_section(Section::Settings);
        draw("settings");
        show(CALM);
        w.set_section(Section::Home);
        w.set_message("That folder is inside one that is already synced".into());
        draw("deletions");
        w.set_message("".into());
        w.set_dialog(Dialog::Deletions);
        draw("dialog");
        w.set_dialog(Dialog::None);
        clicks(&w);
    }

    /// Clicks on the window at the places where the screens above show each button.
    fn clicks(w: &AppWindow) {
        use slint::platform::{PointerEventButton, WindowEvent};
        use std::cell::RefCell;

        let log = Rc::new(RefCell::new(Vec::<String>::new()));
        let note = |text: &'static str| {
            let log = log.clone();
            move || log.borrow_mut().push(text.into())
        };
        w.on_toggle_pause(note("pause"));
        w.on_accept_deletions(note("accept"));
        w.on_my_files_off(note("my files off"));
        let removed = log.clone();
        w.on_remove_folder(move |path| removed.borrow_mut().push(format!("remove {path}")));

        let click = |x: f32, y: f32| {
            let position = slint::LogicalPosition::new(x, y);
            slint::platform::update_timers_and_animations();
            for event in [
                WindowEvent::PointerMoved { position },
                WindowEvent::PointerPressed { position, button: PointerEventButton::Left },
                WindowEvent::PointerReleased { position, button: PointerEventButton::Left },
            ] {
                w.window().dispatch_event(event);
            }
        };
        let taken = || std::mem::take(&mut *log.borrow_mut());

        show(w, Some(&serde_json::from_str(BUSY).unwrap()), false);
        click(824.0, 72.0);
        assert_eq!(taken(), ["pause"]);

        // Folders are sorted with My files first: the second row is Documents.
        click(845.0, 313.0);
        assert!(w.get_dialog() == Dialog::RemoveFolder);
        assert_eq!(w.get_selected().path, "/home/alex/Documents");
        click(824.0, 72.0); // The window behind a question does not react
        assert!(taken().is_empty());
        w.window().dispatch_event(WindowEvent::KeyPressed { text: slint::platform::Key::Escape.into() });
        assert!(w.get_dialog() == Dialog::None);
        assert!(taken().is_empty(), "cancelling must not do anything");

        click(845.0, 313.0);
        let confirm = (100..540).step_by(6).map(|y| y as f32).find(|y| {
            click(630.0, *y);
            w.get_dialog() == Dialog::None
        });
        assert!(confirm.is_some());
        assert_eq!(taken(), ["remove /home/alex/Documents"]);

        click(845.0, 229.0);
        assert!(w.get_dialog() == Dialog::MyFilesOff, "My files has its own question, because nothing is deleted");
        w.set_dialog(Dialog::None);
    }
}
