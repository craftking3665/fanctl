//! Minimales Signal-Handling ohne libc-Crate: SIGINT/SIGTERM/SIGHUP setzen ein Flag,
//! die Hauptschleife prüft es spätestens nach einem Tick und gibt die Lüfter zurück.

use std::sync::atomic::{AtomicBool, Ordering};

static STOP: AtomicBool = AtomicBool::new(false);

extern "C" fn on_signal(_sig: i32) {
    STOP.store(true, Ordering::SeqCst);
}

extern "C" {
    fn signal(signum: i32, handler: extern "C" fn(i32)) -> usize;
}

pub fn install() {
    unsafe {
        signal(1, on_signal); // SIGHUP
        signal(2, on_signal); // SIGINT
        signal(15, on_signal); // SIGTERM
    }
}

#[inline]
pub fn stop() -> bool {
    STOP.load(Ordering::Relaxed)
}
