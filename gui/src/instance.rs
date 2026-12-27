//! Keeps a single window open.

use std::os::linux::net::SocketAddrExt;
use std::os::unix::net::{SocketAddr, UnixListener, UnixStream};
use std::thread;

pub struct Instance(UnixListener);

fn address() -> std::io::Result<SocketAddr> {
    // Abstract addresses disappear with the program, so there is nothing to clean up after a crash.
    let user = std::env::var("XDG_RUNTIME_DIR").or_else(|_| std::env::var("HOME")).unwrap_or_default();
    SocketAddr::from_abstract_name(format!("proton-drive-linux-gui:{user}"))
}

/// Returns `None` if there is already a window, after asking it to show itself.
pub fn claim() -> Option<Instance> {
    let address = address().ok()?;
    match UnixListener::bind_addr(&address) {
        Ok(listener) => Some(Instance(listener)),
        Err(_) => {
            let _ = UnixStream::connect_addr(&address);
            None
        }
    }
}

impl Instance {
    pub fn listen(self, raise: impl Fn() + Send + 'static) {
        thread::spawn(move || self.0.incoming().flatten().for_each(|_| raise()));
    }
}
