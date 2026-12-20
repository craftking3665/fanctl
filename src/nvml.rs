//! NVIDIA-GPU über NVML, zur Laufzeit per dlopen geladen (kein Build-Abhängigkeit,
//! läuft auch ohne GPU-Treiber). Lüfter setzen braucht root + Treiber ≥ 520.

use std::ffi::{c_char, c_int, c_uint, c_void, CStr};

#[link(name = "dl")]
extern "C" {
    fn dlopen(filename: *const c_char, flag: c_int) -> *mut c_void;
    fn dlsym(handle: *mut c_void, symbol: *const c_char) -> *mut c_void;
    fn dlerror() -> *const c_char;
}
const RTLD_NOW: c_int = 2;
const NVML_TEMPERATURE_GPU: c_int = 0;

pub type Device = *mut c_void;
type Ret = c_int;

pub struct Nvml {
    err_str: unsafe extern "C" fn(Ret) -> *const c_char,
    count: unsafe extern "C" fn(*mut c_uint) -> Ret,
    handle: unsafe extern "C" fn(c_uint, *mut Device) -> Ret,
    name: unsafe extern "C" fn(Device, *mut c_char, c_uint) -> Ret,
    temp: unsafe extern "C" fn(Device, c_int, *mut c_uint) -> Ret,
    num_fans: unsafe extern "C" fn(Device, *mut c_uint) -> Ret,
    fan_speed: unsafe extern "C" fn(Device, c_uint, *mut c_uint) -> Ret,
    min_max: Option<unsafe extern "C" fn(Device, *mut c_uint, *mut c_uint) -> Ret>,
    set_fan: unsafe extern "C" fn(Device, c_uint, c_uint) -> Ret,
    set_default: unsafe extern "C" fn(Device, c_uint) -> Ret,
}

unsafe fn sym<T: Copy>(lib: *mut c_void, name: &CStr) -> Option<T> {
    let p = dlsym(lib, name.as_ptr());
    if p.is_null() {
        None
    } else {
        Some(std::mem::transmute_copy(&p))
    }
}

macro_rules! req {
    ($lib:expr, $n:literal) => {
        sym($lib, $n).ok_or_else(|| format!("NVML-Symbol {:?} fehlt (Treiber zu alt?)", $n))?
    };
}

impl Nvml {
    /// Lädt und initialisiert NVML einmal; die Instanz lebt bis Prozessende.
    pub fn load() -> Result<&'static Nvml, String> {
        unsafe {
            let lib = dlopen(c"libnvidia-ml.so.1".as_ptr(), RTLD_NOW);
            if lib.is_null() {
                let e = dlerror();
                let msg = if e.is_null() {
                    "unbekannt".into()
                } else {
                    CStr::from_ptr(e).to_string_lossy().into_owned()
                };
                return Err(format!("libnvidia-ml.so.1 nicht ladbar: {msg}"));
            }
            let init: unsafe extern "C" fn() -> Ret = req!(lib, c"nvmlInit_v2");
            let nv = Nvml {
                err_str: req!(lib, c"nvmlErrorString"),
                count: req!(lib, c"nvmlDeviceGetCount_v2"),
                handle: req!(lib, c"nvmlDeviceGetHandleByIndex_v2"),
                name: req!(lib, c"nvmlDeviceGetName"),
                temp: req!(lib, c"nvmlDeviceGetTemperature"),
                num_fans: req!(lib, c"nvmlDeviceGetNumFans"),
                fan_speed: req!(lib, c"nvmlDeviceGetFanSpeed_v2"),
                min_max: sym(lib, c"nvmlDeviceGetMinMaxFanSpeed"),
                set_fan: req!(lib, c"nvmlDeviceSetFanSpeed_v2"),
                set_default: req!(lib, c"nvmlDeviceSetDefaultFanSpeed_v2"),
            };
            nv.ok(init())?;
            Ok(Box::leak(Box::new(nv)))
        }
    }

    fn ok(&self, r: Ret) -> Result<(), String> {
        if r == 0 {
            Ok(())
        } else {
            let s = unsafe { (self.err_str)(r) };
            let msg = if s.is_null() {
                format!("Fehler {r}")
            } else {
                unsafe { CStr::from_ptr(s) }.to_string_lossy().into_owned()
            };
            Err(format!("NVML: {msg}"))
        }
    }

    pub fn count(&self) -> Result<u32, String> {
        let mut n = 0;
        self.ok(unsafe { (self.count)(&mut n) })?;
        Ok(n)
    }
    pub fn device(&self, i: u32) -> Result<Device, String> {
        let mut d = std::ptr::null_mut();
        self.ok(unsafe { (self.handle)(i, &mut d) })?;
        Ok(d)
    }
    pub fn name(&self, d: Device) -> Result<String, String> {
        let mut b = [0 as c_char; 96];
        self.ok(unsafe { (self.name)(d, b.as_mut_ptr(), b.len() as c_uint) })?;
        Ok(unsafe { CStr::from_ptr(b.as_ptr()) }.to_string_lossy().into_owned())
    }
    #[inline]
    pub fn temp(&self, d: Device) -> Result<u32, String> {
        let mut t = 0;
        self.ok(unsafe { (self.temp)(d, NVML_TEMPERATURE_GPU, &mut t) })?;
        Ok(t)
    }
    pub fn num_fans(&self, d: Device) -> Result<u32, String> {
        let mut n = 0;
        self.ok(unsafe { (self.num_fans)(d, &mut n) })?;
        Ok(n)
    }
    pub fn fan_speed(&self, d: Device, fan: u32) -> Result<u32, String> {
        let mut s = 0;
        self.ok(unsafe { (self.fan_speed)(d, fan, &mut s) })?;
        Ok(s)
    }
    pub fn min_max(&self, d: Device) -> Result<(u32, u32), String> {
        let f = self.min_max.ok_or("nvmlDeviceGetMinMaxFanSpeed fehlt")?;
        let (mut lo, mut hi) = (0, 0);
        self.ok(unsafe { f(d, &mut lo, &mut hi) })?;
        Ok((lo, hi))
    }
    #[inline]
    pub fn set_fan(&self, d: Device, fan: u32, pct: u32) -> Result<(), String> {
        self.ok(unsafe { (self.set_fan)(d, fan, pct) })
    }
    pub fn set_default(&self, d: Device, fan: u32) -> Result<(), String> {
        self.ok(unsafe { (self.set_default)(d, fan) })
    }
}
