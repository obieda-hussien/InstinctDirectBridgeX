//! The Windows named pipe the browser talks to.
//!
//! Not a socket, on purpose. A port would be reachable by anything on the machine that guessed it, and a web page can
//! reach a port; a pipe is created with an ACL for this account, is not routable, and cannot be opened by a page. Both
//! directions of the browser conversation are pipes, and this module is the bridge's end of them.
//!
//! This is not a pipe library. It creates a server on one name, accepts one connection, reads newline-delimited lines
//! and writes them back - which is exactly what the native host speaks. The .NET host does the same thing through
//! `NamedPipeServerStream`; the difference is that this crate carries no dependencies, so the four calls it needs are
//! declared here instead of being pulled in with a package the installer would have to carry.
//!
//! The ACL is `D:(A;;GA;;;OW)`: full access to the owner of the object, and nothing to anyone else. `OW` is the owner
//! rights SID, so the grant follows whoever created the pipe rather than a name written into the binary - the same
//! rule as the host's `PipeOptions.CurrentUserOnly`.

#[cfg(not(windows))]
use std::io;

/// A pipe nobody is listening on, or one that has gone away, is a sentence and not a panic: the tool that asked has to
/// tell the agent something it can act on. Off Windows there is no pipe to open at all, so this is the whole answer.
#[cfg(not(windows))]
fn unsupported() -> io::Error {
    io::Error::new(
        io::ErrorKind::Unsupported,
        "the browser pipe is a Windows named pipe; this core was built for another platform",
    )
}

#[cfg(not(windows))]
pub struct Server {
    name: String,
}

#[cfg(not(windows))]
impl Server {
    /// No pipe, no listener: the name is kept so a caller can say which one it could not open.
    pub fn create(name: &str) -> io::Result<Server> {
        let _ = name;
        Err(unsupported())
    }

    pub fn name(&self) -> &str {
        &self.name
    }

    pub fn accept(self) -> io::Result<Connection> {
        Err(unsupported())
    }
}

#[cfg(not(windows))]
pub struct Connection {
    _private: (),
}

#[cfg(not(windows))]
impl Connection {
    pub fn read_line(&mut self) -> io::Result<Option<String>> {
        Err(unsupported())
    }

    pub fn read_line_until(&mut self, _deadline: Option<std::time::Instant>) -> io::Result<Option<String>> {
        Err(unsupported())
    }

    pub fn write_line(&mut self, _line: &str) -> io::Result<()> {
        Err(unsupported())
    }
}

#[cfg(windows)]
pub use self::windows::{Connection, Server};

#[cfg(windows)]
mod windows {
    use std::io::{Read, Write};
    use std::os::windows::io::{AsRawHandle, FromRawHandle, RawHandle};
    use std::time::{Duration, Instant};

    /// PIPE_ACCESS_DUPLEX: this end both reads and writes.
    const PIPE_ACCESS_DUPLEX: u32 = 0x0000_0003;
    /// PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT: bytes, not messages, read as they arrive, blocking waits.
    const PIPE_MODE: u32 = 0x0000_0000;
    /// PIPE_UNLIMITED_INSTANCES: a second browser is a second connection, not a refusal.
    const PIPE_UNLIMITED_INSTANCES: u32 = 255;
    /// ERROR_PIPE_CONNECTED: the client was already there when we started waiting, which is success, not failure.
    const ERROR_PIPE_CONNECTED: u32 = 535;
    /// ERROR_BROKEN_PIPE: the other end went away.
    const ERROR_BROKEN_PIPE: i32 = 109;
    /// SDDL_REVISION_1, the only revision of the security-descriptor language there is.
    const SDDL_REVISION_1: u32 = 1;
    /// Full access for the object's owner, and nothing for anybody else.
    const OWNER_ONLY: &str = "D:(A;;GA;;;OW)";

    type Handle = RawHandle;

    #[link(name = "kernel32")]
    extern "system" {
        fn CreateNamedPipeW(
            name: *const u16,
            open_mode: u32,
            pipe_mode: u32,
            max_instances: u32,
            out_buffer: u32,
            in_buffer: u32,
            timeout: u32,
            security: *const core::ffi::c_void,
        ) -> Handle;
        fn ConnectNamedPipe(handle: Handle, overlapped: *mut core::ffi::c_void) -> i32;
        fn CloseHandle(handle: Handle) -> i32;
        fn PeekNamedPipe(
            handle: Handle,
            buffer: *mut core::ffi::c_void,
            size: u32,
            read: *mut u32,
            available: *mut u32,
            left: *mut u32,
        ) -> i32;
        fn GetLastError() -> u32;
        fn LocalFree(memory: *mut core::ffi::c_void) -> *mut core::ffi::c_void;
    }

    #[link(name = "advapi32")]
    extern "system" {
        fn ConvertStringSecurityDescriptorToSecurityDescriptorW(
            sddl: *const u16,
            revision: u32,
            descriptor: *mut *mut core::ffi::c_void,
            size: *mut u32,
        ) -> i32;
    }

    /// A wide, null-terminated copy of a Rust string, which is what every one of these calls takes.
    fn wide(text: &str) -> Vec<u16> {
        text.encode_utf16().chain(std::iter::once(0)).collect()
    }

    /// The full pipe path Windows wants: `\\.\pipe\<name>`.
    fn path_of(name: &str) -> String {
        format!("\\\\.\\pipe\\{}", name)
    }

    /// A security descriptor that names no account, only the object's owner. Freed by the caller.
    struct Descriptor(*mut core::ffi::c_void);

    impl Descriptor {
        fn owner_only() -> std::io::Result<Descriptor> {
            let sddl = wide(OWNER_ONLY);
            let mut descriptor: *mut core::ffi::c_void = std::ptr::null_mut();
            let mut size = 0u32;
            let ok = unsafe {
                ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    sddl.as_ptr(),
                    SDDL_REVISION_1,
                    &mut descriptor,
                    &mut size,
                )
            };
            if ok == 0 {
                return Err(std::io::Error::last_os_error());
            }
            Ok(Descriptor(descriptor))
        }

        fn as_ptr(&self) -> *const core::ffi::c_void {
            self.0
        }
    }

    impl Drop for Descriptor {
        fn drop(&mut self) {
            if !self.0.is_null() {
                unsafe { LocalFree(self.0) };
            }
        }
    }

    /// One listening instance of one name. Accepting consumes it: a pipe instance serves one connection, which is how
    /// the host's own listener works, and the accept loop makes the next instance.
    pub struct Server {
        handle: Handle,
        name: String,
    }

    impl Server {
        pub fn create(name: &str) -> std::io::Result<Server> {
            let descriptor = Descriptor::owner_only()?;
            let full = wide(&path_of(name));
            let handle = unsafe {
                CreateNamedPipeW(
                    full.as_ptr(),
                    PIPE_ACCESS_DUPLEX,
                    PIPE_MODE,
                    PIPE_UNLIMITED_INSTANCES,
                    64 * 1024,
                    64 * 1024,
                    0,
                    descriptor.as_ptr(),
                )
            };
            // INVALID_HANDLE_VALUE is -1 as a handle. A name already owned by another bridge lands here, and that is a
            // sentence for the caller, not a panic: one of the two answers and the other stays out of the way.
            if handle as isize == -1 {
                return Err(std::io::Error::last_os_error());
            }
            Ok(Server { handle, name: name.to_string() })
        }

        pub fn name(&self) -> &str {
            &self.name
        }

        /// Waits for the other end. Consumes the instance, so the caller loops to make the next one.
        pub fn accept(self) -> std::io::Result<Connection> {
            let handle = self.handle;
            // The handle now belongs to the connection: forgetting the server stops it closing the handle underneath it.
            std::mem::forget(self);
            let ok = unsafe { ConnectNamedPipe(handle, std::ptr::null_mut()) };
            if ok == 0 {
                let error = unsafe { GetLastError() };
                if error != ERROR_PIPE_CONNECTED {
                    unsafe { CloseHandle(handle) };
                    return Err(std::io::Error::from_raw_os_error(error as i32));
                }
            }
            let file = unsafe { std::fs::File::from_raw_handle(handle) };
            Ok(Connection { file, buffer: Vec::new() })
        }
    }

    impl Drop for Server {
        fn drop(&mut self) {
            unsafe { CloseHandle(self.handle) };
        }
    }

    // A pipe handle is a kernel handle: it is valid across the threads of this process, and the server owns exactly one
    // of them, so moving that ownership to the thread that waits on it is what the accept loop does anyway. The
    // compiler cannot know that about a raw pointer, which is the only reason this is written out.
    unsafe impl Send for Server {}

    /// The connected end: newline-delimited JSON in both directions.
    pub struct Connection {
        file: std::fs::File,
        buffer: Vec<u8>,
    }

    impl Connection {
        /// Reads one line, waiting as long as it takes. A closed pipe is `None`, which is an answer: the other end is
        /// gone.
        pub fn read_line(&mut self) -> std::io::Result<Option<String>> {
            self.read_line_until(None)
        }

        /// Reads one line, or gives up at the deadline. A browser that went quiet must not hold a tool call open, and a
        /// synchronous read on a pipe with nothing in it never returns - so the wait is a peek and a short sleep rather
        /// than a blocking read.
        pub fn read_line_until(&mut self, deadline: Option<Instant>) -> std::io::Result<Option<String>> {
            loop {
                if let Some(at) = self.buffer.iter().position(|byte| *byte == b'\n') {
                    let line: Vec<u8> = self.buffer.drain(..=at).collect();
                    let text = String::from_utf8_lossy(&line[..line.len().saturating_sub(1)])
                        .trim_end_matches('\r')
                        .to_string();
                    return Ok(Some(text));
                }

                let mut available = 0u32;
                let ok = unsafe {
                    PeekNamedPipe(
                        self.file.as_raw_handle(),
                        std::ptr::null_mut(),
                        0,
                        std::ptr::null_mut(),
                        &mut available,
                        std::ptr::null_mut(),
                    )
                };
                if ok == 0 {
                    let error = std::io::Error::last_os_error();
                    if error.raw_os_error() == Some(ERROR_BROKEN_PIPE) {
                        return Ok(None);
                    }
                    return Err(error);
                }

                if available > 0 {
                    let mut chunk = [0u8; 8192];
                    match self.file.read(&mut chunk) {
                        Ok(0) => return Ok(None),
                        Ok(read) => self.buffer.extend_from_slice(&chunk[..read]),
                        Err(error) => return Err(error),
                    }
                    continue;
                }

                if let Some(deadline) = deadline {
                    if Instant::now() >= deadline {
                        return Err(std::io::Error::new(
                            std::io::ErrorKind::TimedOut,
                            "the browser did not answer in time",
                        ));
                    }
                }
                std::thread::sleep(Duration::from_millis(10));
            }
        }

        pub fn write_line(&mut self, line: &str) -> std::io::Result<()> {
            self.file.write_all(line.as_bytes())?;
            self.file.write_all(b"\n")?;
            self.file.flush()
        }
    }
}
