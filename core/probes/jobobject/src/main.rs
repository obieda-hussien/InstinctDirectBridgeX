//! What a kill-on-close job object costs in a Windows release binary, and that it actually works.
//!
//! The tunnel supervisor has to put the tunnel client in a job the kernel kills when this process dies: a crash of the
//! bridge must not leave a machine reachable from the internet. That is the one guarantee the job object exists to
//! give, and it cannot be built out of the standard library alone. This probe is the measurement the owner hears before
//! the dependency is taken - the same shape as the rustls and egui probes - and it runs the API rather than naming it.

#[cfg(windows)]
fn main() {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Foundation::HANDLE;
    use windows_sys::Win32::System::JobObjects::{
        AssignProcessToJobObject, CreateJobObjectW, JobObjectExtendedLimitInformation, SetInformationJobObject,
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
    };

    unsafe {
        let job = CreateJobObjectW(std::ptr::null(), std::ptr::null());
        if job.is_null() {
            println!("the job object could not be created");
            std::process::exit(1);
        }

        let mut limits: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = std::mem::zeroed();
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        let set = SetInformationJobObject(
            job,
            JobObjectExtendedLimitInformation,
            &limits as *const _ as *const std::ffi::c_void,
            std::mem::size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
        );

        // A child that would outlive this process if nothing killed it: the tunnel client's shape.
        let mut child = std::process::Command::new("cmd")
            .args(["/c", "ping -n 30 127.0.0.1"])
            .spawn()
            .expect("a child process");
        let assigned = AssignProcessToJobObject(job, child.as_raw_handle() as HANDLE);

        println!(
            "job created: {}, kill-on-close set: {}, child assigned: {}, child pid: {}",
            !job.is_null(),
            set != 0,
            assigned != 0,
            child.id()
        );

        // The handle closes when this process ends, and with it the child. Nothing else has to run.
        let _ = child.kill();
    }
}

#[cfg(not(windows))]
fn main() {
    println!("this probe only measures anything on Windows");
}
