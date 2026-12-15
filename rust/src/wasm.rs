//! Synchronous ABI v1. One instance owns one prepared plan and a reusable mailbox.
//! Calls are synchronous and must not overlap on one instance.
//!
//! 1. Call `input(len)`, refresh the memory view and copy exactly `len` bytes.
//! 2. Call one operation. Its signed return value gives the response length
//!    in bytes. Positive means JSON, negative means a UTF-8 diagnostic.
//! 3. Read `output()` from a fresh memory view and copy the absolute length
//!    before reusing the mailbox. Both allocation and execution may grow memory.
//!
//! A returned diagnostic permits another request. After a trap, discard the
//! instance because execution may have stopped with a live mutable borrow.
use crate::{
    Application, Plan,
    plan::{
        Failure,
        runtime::{Preview, Validated},
        strict,
    },
};
use std::cell::RefCell;

thread_local! {
    static PLAN: RefCell<Option<Plan>> = const { RefCell::new(None) };
    static BYTES: RefCell<Vec<u8>> = const { RefCell::new(Vec::new()) };
}

/// Resize the mailbox and return its writable address. The guest retains ownership.
#[unsafe(no_mangle)]
pub extern "C" fn input(len: usize) -> *mut u8 {
    BYTES.with_borrow_mut(|b| {
        b.resize(len, 0);
        b.as_mut_ptr()
    })
}

/// Borrow the last response. Its length comes from the preceding operation.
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

/// Admit the original artifact bytes and return the revision as a JSON string.
/// A failed load leaves the last admitted plan available.
#[unsafe(no_mangle)]
pub extern "C" fn load_v1() -> i32 {
    exchange(|bytes| {
        let application = Application::load(bytes)?;
        let revision = serde_json::to_vec(&application.revision).unwrap();
        let plan = application.into_preview()?;
        PLAN.set(Some(plan));
        Ok(revision)
    })
}

/// Evaluate a JSON pair `[snapshot, command]` without storing the resulting row.
/// Domain rejections and structured input issues are JSON results. Malformed
/// snapshots, unsafe states and evaluation failures use the diagnostic channel.
#[unsafe(no_mangle)]
pub extern "C" fn preview_v1() -> i32 {
    exchange(|bytes| {
        PLAN.with_borrow(|current| {
            let plan = current.as_ref().ok_or("no loaded application")?;
            let pair = strict::request(bytes).map_err(|e| e.to_string())?;
            let Preview(state, command) =
                serde_json::from_value(pair).map_err(|e| e.to_string())?;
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

/// Decode a command without a snapshot. Return the normalized command under
/// `value` or the input issues under `errors`. Business guards run only in preview
/// or native execution.
#[unsafe(no_mangle)]
pub extern "C" fn validate_v1() -> i32 {
    exchange(|bytes| {
        PLAN.with_borrow(|current| {
            let plan = current.as_ref().ok_or("no loaded application")?;
            let command = strict::request(bytes).map_err(|e| e.to_string())?;
            match plan.command_row(command) {
                Ok(row) => serde_json::to_vec(&Validated {
                    value: plan.command.normalized(row),
                }),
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

    fn model() -> Value {
        json!({
            "application":{"id":"test","revision":1},"partition":"local","workflows":[],
            "entities":[{"state":{"entity":"Test","repository":"atomicEntity",
                "state":[["ok","flag"]],"invariant":{"entity":"ok"},"seeds":[]},
                "transitions":[{"version":3,"operation":"Run","revision":1,"source":"test",
                  "verification":"z3-unsat","textOutcomes":["ok"],
                  "command":[["tags",{"collection":[["label","text"]]}],["active","flag"]],
                  "validation":{"defaults":[["active","missing",true]],"rules":[]},
                  "guards":[],"body":{"ret":"ok"}}],"queries":[],"creates":[]}],
            "endpoints":[{"decision":["run","/rows/{id}",{"id":"Run","revision":1},[["ok",200]],null]}]
        })
    }

    #[test]
    fn private_commands_prevent_distribution_of_the_catalog() {
        let mut mixed = model();
        let commands = mixed["entities"][0]["transitions"].as_array_mut().unwrap();
        let mut private = commands[0].clone();
        private["operation"] = json!("Internal");
        commands.push(private);
        let artifact = crate::package(&mixed.to_string()).unwrap();
        let app = crate::Application::load(artifact.as_bytes()).unwrap();
        assert!(app.typescript().unwrap_err().contains("fully exposed"));
        assert!(
            call(load_v1, artifact.as_bytes())
                .unwrap_err()
                .contains("fully exposed")
        );
    }

    fn load() {
        let artifact = crate::package(&model().to_string()).unwrap();
        let revision = call(load_v1, artifact.as_bytes()).unwrap();
        assert_eq!(revision.as_str().unwrap().len(), 64);
    }

    #[cfg(feature = "host")]
    #[test]
    fn framed_revision_and_failed_reload_use_the_same_mailbox() {
        let mut model = model();
        model["queries"] = json!([]);
        let payload = json!({
            "model":model, "results":[],
            "requires":["atomic-entity","decision","http","transitions"]
        });
        let frame = crate::package_application(&payload.to_string()).unwrap();
        let pin = call(load_v1, frame.as_bytes()).unwrap();
        assert_eq!(pin, crate::plan::fingerprint(&frame));
        let broken = frame.replace("Test", "test");
        assert!(call(load_v1, broken.as_bytes()).is_err());
        let value = call(validate_v1, br#"{"tags":[]}"#).unwrap();
        assert_eq!(value["value"]["active"], true);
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
    fn duplicate_input_members_fail_without_poisoning_the_mailbox() {
        load();
        assert!(call(validate_v1, br#"{"tags":[{"label":"A","l\u0061bel":"B"}]}"#).is_err());
        assert!(call(preview_v1, br#"[{"ok":false,"ok":true},{"tags":[]}]"#).is_err());
        assert_eq!(
            call(validate_v1, br#"{"tags":[]}"#).unwrap()["value"]["active"],
            true
        );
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
