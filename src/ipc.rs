//! Steuer-Socket: Unix-Datagram unter /run/fanctl.sock (0660, Gruppe aus Config).
//! Der Client bindet eine abstrakte Adresse, damit der Daemon antworten kann.

use crate::DEFAULT_SOCKET;
use std::fs;
use std::os::linux::net::SocketAddrExt;
use std::os::unix::fs::PermissionsExt;
use std::os::unix::net::{SocketAddr, UnixDatagram};
use std::path::Path;
use std::time::Duration;

pub fn socket_path() -> String {
    if let Ok(p) = std::env::var("FANCTL_SOCKET") {
        return p;
    }
    if Path::new(DEFAULT_SOCKET).exists() {
        return DEFAULT_SOCKET.into();
    }
    if let Ok(d) = std::env::var("XDG_RUNTIME_DIR") {
        let p = format!("{d}/fanctl.sock"); // vom --dry-run-Daemon
        if Path::new(&p).exists() {
            return p;
        }
    }
    DEFAULT_SOCKET.into()
}

pub fn request(path: &str, msg: &str) -> Result<String, String> {
    let name = format!("fanctl-cli-{}", std::process::id());
    let addr = SocketAddr::from_abstract_name(name.as_bytes()).map_err(|e| e.to_string())?;
    let s = UnixDatagram::bind_addr(&addr).map_err(|e| format!("Socket: {e}"))?;
    s.connect(path)
        .map_err(|e| format!("Daemon nicht erreichbar ({path}): {e} – läuft 'systemctl status fanctl'?"))?;
    s.set_read_timeout(Some(Duration::from_secs(3))).ok();
    s.send(msg.as_bytes()).map_err(|e| format!("Senden: {e}"))?;
    let mut buf = vec![0u8; 64 * 1024];
    let n = s.recv(&mut buf).map_err(|e| format!("keine Antwort vom Daemon: {e}"))?;
    Ok(String::from_utf8_lossy(&buf[..n]).into_owned())
}

pub fn client(args: &[String]) -> Result<(), String> {
    let r = request(&socket_path(), &args.join(" "))?;
    if let Some(e) = r.strip_prefix("Fehler: ") {
        return Err(e.trim_end().to_string());
    }
    print!("{r}");
    Ok(())
}

fn group_id(name: &str) -> Option<u32> {
    fs::read_to_string("/etc/group").ok()?.lines().find_map(|l| {
        let mut it = l.split(':');
        (it.next()? == name).then(|| it.nth(1)?.parse().ok()).flatten()
    })
}

pub fn bind_server(path: &str, group: Option<&str>) -> Result<UnixDatagram, String> {
    let _ = fs::remove_file(path);
    let s = UnixDatagram::bind(path).map_err(|e| format!("{path}: {e}"))?;
    let mode = if let Some(g) = group {
        match group_id(g) {
            Some(gid) => {
                std::os::unix::fs::chown(path, None, Some(gid)).map_err(|e| format!("chown {path}: {e}"))?;
                0o660
            }
            None => {
                eprintln!("Warnung: Gruppe '{g}' unbekannt – Socket nur für root");
                0o600
            }
        }
    } else {
        0o600
    };
    fs::set_permissions(path, fs::Permissions::from_mode(mode)).map_err(|e| format!("chmod {path}: {e}"))?;
    Ok(s)
}
