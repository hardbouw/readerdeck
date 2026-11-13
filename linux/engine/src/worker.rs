//! Every PDFium call in ReaderDeck runs on ONE thread ("pdfium"), shared by
//! all engines, because PDFium keeps process-wide state and is not safe for
//! concurrent use. Linux counterpart of the Swift PDFiumActor and the Kotlin
//! PdfiumDispatcher.
//!
//! `submit` queues a job and returns a [`Reply`], which is both a future
//! (for the GTK main loop) and blockable with [`Reply::wait`] (tests, PoC).

use std::any::Any;
use std::future::Future;
use std::panic::{self, AssertUnwindSafe};
use std::pin::Pin;
use std::sync::mpsc::{self, Sender};
use std::sync::{Arc, Condvar, Mutex, OnceLock};
use std::task::{Context, Poll, Waker};
use std::thread;

use crate::ffi;

type Job = Box<dyn FnOnce() + Send>;

static QUEUE: OnceLock<Mutex<Sender<Job>>> = OnceLock::new();

fn queue() -> Sender<Job> {
    QUEUE
        .get_or_init(|| {
            let (tx, rx) = mpsc::channel::<Job>();
            thread::Builder::new()
                .name("pdfium".into())
                .spawn(move || {
                    init_library();
                    for job in rx {
                        job();
                    }
                })
                .expect("cannot start the PDFium thread");
            Mutex::new(tx)
        })
        .lock()
        .unwrap()
        .clone()
}

/// Initialise PDFium once per process. PDFium has no matching re-init after
/// FPDF_DestroyLibrary, so it is never destroyed.
///
/// V8: the pinned bblanchon build has its snapshot compiled in
/// (v8_use_external_startup_data=false, no ICU), so with a NULL isolate and
/// platform FPDF_InitLibraryWithConfig sets up V8 itself.
fn init_library() {
    unsafe {
        let mut config: ffi::FPDF_LIBRARY_CONFIG = std::mem::zeroed();
        config.version = 2;
        ffi::FPDF_InitLibraryWithConfig(&config);
    }
}

pub(crate) fn on_pdfium_thread() -> bool {
    thread::current().name() == Some("pdfium")
}

/// Runs `f` on the PDFium thread.
pub(crate) fn submit<T: Send + 'static>(f: impl FnOnce() -> T + Send + 'static) -> Reply<T> {
    let state = Arc::new(Shared { slot: Mutex::new(Slot { value: None, waker: None }), ready: Condvar::new() });
    let s = state.clone();
    let job: Job = Box::new(move || {
        let result = panic::catch_unwind(AssertUnwindSafe(f));
        let mut slot = s.slot.lock().unwrap();
        slot.value = Some(result);
        if let Some(w) = slot.waker.take() {
            w.wake();
        }
        s.ready.notify_all();
    });
    queue().send(job).expect("PDFium thread is gone");
    Reply { state }
}

/// Fire-and-forget (used by Drop).
pub(crate) fn submit_detached(f: impl FnOnce() + Send + 'static) {
    let _ = queue().send(Box::new(move || {
        let _ = panic::catch_unwind(AssertUnwindSafe(f));
    }));
}

struct Slot<T> {
    value: Option<Result<T, Box<dyn Any + Send>>>,
    waker: Option<Waker>,
}

struct Shared<T> {
    slot: Mutex<Slot<T>>,
    ready: Condvar,
}

/// Result of a job on the PDFium thread. A panic in the job is re-raised in
/// the caller.
#[must_use]
pub struct Reply<T> {
    state: Arc<Shared<T>>,
}

impl<T> Reply<T> {
    /// Lets the job run without waiting for its result (it is already queued;
    /// jobs run in submission order).
    pub fn detach(self) {}

    /// Blocks the calling thread until the job is done. Never call this on
    /// the GTK main thread (await instead) or on the PDFium thread itself.
    pub fn wait(self) -> T {
        assert!(!on_pdfium_thread(), "Reply::wait on the PDFium thread would deadlock");
        let mut slot = self.state.slot.lock().unwrap();
        loop {
            if let Some(v) = slot.value.take() {
                return unwrap_job(v);
            }
            slot = self.state.ready.wait(slot).unwrap();
        }
    }
}

impl<T> Future for Reply<T> {
    type Output = T;
    fn poll(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<T> {
        let mut slot = self.state.slot.lock().unwrap();
        match slot.value.take() {
            Some(v) => Poll::Ready(unwrap_job(v)),
            None => {
                slot.waker = Some(cx.waker().clone());
                Poll::Pending
            }
        }
    }
}

fn unwrap_job<T>(v: Result<T, Box<dyn Any + Send>>) -> T {
    match v {
        Ok(v) => v,
        Err(p) => panic::resume_unwind(p),
    }
}
