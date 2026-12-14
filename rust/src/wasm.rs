//! Synchronous ABI v1. One instance owns one prepared plan and a reusable mailbox.
//! The caller copies bytes before the next call. No caller-supplied pointer is dereferenced.
use crate::{Plan, plan::Object};
use std::cell::RefCell;

thread_local! {
    static PLAN: RefCell<Option<Plan>> = const { RefCell::new(None) };
    static BYTES: RefCell<Vec<u8>> = const { RefCell::new(Vec::new()) };
}

#[unsafe(no_mangle)]
pub extern "C" fn input(len: usize) -> *mut u8 {
    BYTES.with_borrow_mut(|b| {
        b.resize(len, 0);
        b.as_mut_ptr()
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn output() -> *const u8 {
    BYTES.with_borrow(|b| b.as_ptr())
}

// Positive length indicates JSON, negative length indicates a UTF-8 diagnostic.
fn exchange(f: impl FnOnce(&[u8]) -> Result<Vec<u8>, String>) -> i32 {
    BYTES.with_borrow_mut(|bytes| match f(bytes) {
        Ok(reply) => {
            *bytes = reply;
            bytes.len() as i32
        }
        Err(message) => {
            *bytes = message.into_bytes();
            -(bytes.len() as i32)
        }
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn load_v1() -> i32 {
    exchange(|bytes| {
        let plan = Plan::load(bytes)?;
        let revision = serde_json::to_vec(&plan.revision).unwrap();
        PLAN.set(Some(plan));
        Ok(revision)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn preview_v1() -> i32 {
    exchange(|bytes| {
        PLAN.with_borrow(|current| {
            let plan = current.as_ref().ok_or("no loaded application")?;
            let (state, command): (Object, serde_json::Value) =
                serde_json::from_slice(bytes).map_err(|e| e.to_string())?;
            let before = plan.snapshot(state)?;
            if !plan.safe(&before) {
                return Err("snapshot violates invariant".into());
            }
            let cmd = match plan.command_row(command) {
                Ok(row) => row,
                Err(issues) if plan.structured_errors() => {
                    return serde_json::to_vec(&issues).map_err(|e| e.to_string());
                }
                Err(issues) => return Err(issues.first()),
            };
            let result = plan.decide(&before, &cmd)?;
            serde_json::to_vec(&result.response(plan)).map_err(|e| e.to_string())
        })
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn validate_v1() -> i32 {
    exchange(|bytes| {
        PLAN.with_borrow(|current| {
            let plan = current.as_ref().ok_or("no loaded application")?;
            let command = serde_json::from_slice(bytes).map_err(|e| e.to_string())?;
            match plan.command_row(command) {
                Ok(row) => {
                    serde_json::to_vec(&serde_json::json!({"value":plan.command.normalized(row)}))
                }
                Err(issues) => serde_json::to_vec(&issues),
            }
            .map_err(|e| e.to_string())
        })
    })
}
