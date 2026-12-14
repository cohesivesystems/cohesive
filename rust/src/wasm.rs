//! Synchronous ABI v1. One instance owns one prepared plan and a reusable mailbox.
//! The caller copies bytes before the next call. No caller-supplied pointer is dereferenced.
use crate::{
    Plan,
    plan::{Failure, Object},
};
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
            match plan.execute(command, || Ok(&before)) {
                Ok((_, decision)) => serde_json::to_vec(&decision.response(plan)),
                Err(Failure::Input(issues)) => serde_json::to_vec(&issues),
                Err(Failure::Malformed(e) | Failure::Snapshot(e) | Failure::Execution(e)) => {
                    return Err(e);
                }
            }
            .map_err(|e| e.to_string())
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

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::{Value, json};

    fn call(entry: extern "C" fn() -> i32, bytes: &[u8]) -> Result<Value, String> {
        input(bytes.len());
        BYTES.with_borrow_mut(|buf| buf.copy_from_slice(bytes));
        let size = entry();
        BYTES.with_borrow(|buf| {
            assert_eq!(size.unsigned_abs() as usize, buf.len());
            if size < 0 {
                Err(String::from_utf8(buf.clone()).unwrap())
            } else {
                Ok(serde_json::from_slice(buf).unwrap())
            }
        })
    }

    fn load() {
        let model = json!({
            "version":3, "entity":"Test", "operation":"Run", "source":"test",
            "repository":"atomicEntity", "verification":"z3-unsat",
            "state":[["ok","flag"]], "invariant":{"entity":"ok"},
            "command":[["tags",{"collection":[["label","text"]]}],["active","flag"]],
            "validation":{"defaults":[["active","missing",true]],"rules":[]},
            "guards":[], "body":{"ret":"ok"}, "responses":[["ok",200]],
            "post":"/rows/{id}", "seeds":[]
        });
        let artifact = crate::package(&model.to_string());
        let revision = call(load_v1, artifact.as_bytes()).unwrap();
        assert_eq!(revision.as_str().unwrap().len(), 64);
    }

    #[test]
    fn normalization_preserves_admitted_fields_and_defaults() {
        load();
        let result = call(validate_v1, br#"{"tags":[{"label":"A","other":2}]}"#).unwrap();
        assert_eq!(
            result,
            json!({"value":{"tags":[{"label":"A"}],"active":true}})
        );
        let invalid = call(validate_v1, br#"{"tags":[{}]}"#).unwrap();
        assert_eq!(invalid["errors"][0]["path"], "/tags/0/label");
    }

    #[test]
    fn bad_snapshot_and_failed_reload_leave_the_original_plan_usable() {
        load();
        assert!(call(load_v1, b"{}").is_err());
        assert!(
            call(preview_v1, br#"[{"ok":false},{"tags":[]}]"#)
                .unwrap_err()
                .contains("invariant")
        );
        let result = call(preview_v1, br#"[{"ok":true},{"tags":[]}]"#).unwrap();
        assert_eq!(result["after"], json!({"ok":true}));
        assert_eq!(result["outcome"], "ok");
    }
}
