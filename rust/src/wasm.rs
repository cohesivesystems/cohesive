//! Synchronous ABI v1. One instance owns one prepared plan and a reusable mailbox.
//! Calls are synchronous and must not overlap on one instance.
//!
//! 1. Call `input(len)`, refresh the memory view and copy exactly `len` bytes.
//! 2. Call one operation. Its signed return value gives the response length
//!    in bytes. Positive means JSON or a binary delta, negative means a UTF-8 diagnostic.
//! 3. Read `output()` from a fresh memory view and copy the absolute length
//!    before reusing the mailbox. Both allocation and execution may grow memory.
//!
//! A returned diagnostic permits another request. After a trap, discard the
//! instance because execution may have stopped with a live mutable borrow.
use crate::{
    Application, Plan,
    plan::{
        Failure, Row,
        runtime::{Preview, PreviewLayout, Validated},
        strict,
    },
};
use std::cell::RefCell;

// Bound both the handle table and the aggregate accepted snapshot input.
const MAX_HANDLES: usize = 1024;
const MAX_SNAPSHOT_BYTES: usize = 64 * 1024 * 1024;

// IDs never repeat within an instance, even after reloading the same revision.
#[derive(Default)]
struct Snapshots {
    revision: String,
    last: u32,
    rows: std::collections::BTreeMap<u32, (Row, usize)>,
    bytes: usize,
    layout: std::cell::OnceCell<Option<PreviewLayout>>,
}

thread_local! {
    static SNAPSHOTS: RefCell<Snapshots> = RefCell::new(Snapshots::default());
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

// Positive length indicates a result, negative length indicates a UTF-8 diagnostic.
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
        let identity = application.revision.clone();
        let plan = application.into_preview()?;
        SNAPSHOTS.with_borrow_mut(|s| {
            s.rows.clear();
            s.bytes = 0;
            s.layout.take();
            s.revision = identity;
        });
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
            let mut before = plan.snapshot(state)?;
            evaluate(plan, &mut before, command, false)
        })
    })
}

fn evaluate(
    plan: &Plan,
    before: &mut Row,
    command: serde_json::Value,
    delta: bool,
) -> Result<Vec<u8>, String> {
    let result = if delta {
        plan.prepare_command(command)
            .and_then(|cmd| plan.sparse(before, &cmd).map_err(Failure::Execution))
            .map(|d| serde_json::to_vec(&d.delta(plan)))
    } else {
        plan.execute(command, || Ok(&*before))
            .map(|(_, d)| serde_json::to_vec(&d.response(plan)))
    };
    match result {
        Ok(bytes) => bytes,
        Err(Failure::Input(issues)) => serde_json::to_vec(&issues),
        Err(Failure::Malformed(e) | Failure::Snapshot(e) | Failure::Execution(e)) => return Err(e),
    }
    .map_err(|e| e.to_string())
}

/// Validate one JSON snapshot and return an instance-local ID.
#[unsafe(no_mangle)]
pub extern "C" fn pin_v1() -> i32 {
    exchange(|bytes| {
        PLAN.with_borrow(|current| {
            let plan = current.as_ref().ok_or("no loaded application")?;
            let state = strict::request_object(bytes).map_err(|e| e.to_string())?;
            let row = plan.snapshot(state)?;
            if !plan.safe(&row) {
                return Err("snapshot violates invariant".into());
            }
            SNAPSHOTS.with_borrow_mut(|s| {
                let id = s.last.checked_add(1).ok_or("snapshot IDs exhausted")?;
                if s.rows.len() >= MAX_HANDLES || bytes.len() > MAX_SNAPSHOT_BYTES - s.bytes {
                    return Err("resident snapshot limit exceeded".into());
                }
                s.rows.insert(id, (row, bytes.len()));
                s.bytes += bytes.len();
                s.last = id;
                Ok(id.to_string().into_bytes())
            })
        })
    })
}

/// Release a row. The caller must discard the ID.
#[unsafe(no_mangle)]
pub extern "C" fn dispose_v1(id: u32) -> i32 {
    exchange(|_| {
        SNAPSHOTS.with_borrow_mut(|s| {
            let (_, size) = s.rows.remove(&id).ok_or("stale snapshot")?;
            s.bytes -= size;
            Ok(b"null".to_vec())
        })
    })
}

/// Evaluate a JSON command against the immutable row, returning the full result.
#[unsafe(no_mangle)]
pub extern "C" fn resident_v1(id: u32) -> i32 {
    resident(id, false)
}

/// Return the same decision with changed fields in place of the full row.
#[unsafe(no_mangle)]
pub extern "C" fn delta_v1(id: u32) -> i32 {
    resident(id, true)
}

fn resident(id: u32, delta: bool) -> i32 {
    exchange(|bytes| {
        PLAN.with_borrow(|current| {
            let plan = current.as_ref().ok_or("no loaded application")?;
            SNAPSHOTS.with_borrow_mut(|s| {
                let (row, _) = s.rows.get_mut(&id).ok_or("stale snapshot")?;
                let command = strict::request(bytes).map_err(|e| e.to_string())?;
                evaluate(plan, row, command, delta)
            })
        })
    })
}

/// Export the layout for the current revision once when binding a client.
#[unsafe(no_mangle)]
pub extern "C" fn codec_v1() -> i32 {
    exchange(|_| {
        PLAN.with_borrow(|p| {
            let plan = p.as_ref().ok_or("no loaded application")?;
            SNAPSHOTS.with_borrow(|s| {
                let layout = s.layout.get_or_init(|| plan.preview_layout());
                serde_json::to_vec(&(&s.revision, layout)).map_err(|e| e.to_string())
            })
        })
    })
}

/// Binary command and delta. Negative lengths still denote UTF-8 diagnostics.
#[unsafe(no_mangle)]
pub extern "C" fn binary_delta_v1(id: u32) -> i32 {
    exchange(|bytes| {
        PLAN.with_borrow(|p| {
            let plan = p.as_ref().ok_or("no loaded application")?;
            SNAPSHOTS.with_borrow_mut(|s| {
                let (row, _) = s.rows.get_mut(&id).ok_or("stale snapshot")?;
                let layout = s
                    .layout
                    .get()
                    .and_then(Option::as_ref)
                    .ok_or("binary layout unavailable")?;
                plan.binary_delta(layout, row, bytes)
            })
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
        invoke(|| entry(), bytes)
    }

    fn invoke(entry: impl FnOnce() -> i32, bytes: &[u8]) -> Result<Value, String> {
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

    #[test]
    fn snapshots_survive_errors_but_not_disposal_or_successful_reload() {
        load();
        let pin = || call(pin_v1, br#"{"ok":true}"#).unwrap().as_u64().unwrap() as u32;
        let first = pin();
        let second = pin();
        assert_ne!(first, second);
        let command = br#"{"tags":[]}"#;
        assert!(call(pin_v1, br#"{"ok":false}"#).is_err());
        assert!(call(load_v1, b"{}").is_err());
        assert!(invoke(|| delta_v1(first), b"{").is_err());
        assert_eq!(
            invoke(|| delta_v1(first), command).unwrap()["changes"],
            json!({})
        );
        assert_eq!(
            invoke(|| resident_v1(first), command).unwrap()["after"],
            json!({"ok":true})
        );
        invoke(|| dispose_v1(first), b"").unwrap();
        assert!(invoke(|| resident_v1(first), command).is_err());
        assert!(invoke(|| dispose_v1(first), b"").is_err());
        assert!(invoke(|| resident_v1(second), command).is_ok());
        load();
        let third = pin();
        assert_ne!(third, second);
        assert!(invoke(|| delta_v1(second), command).is_err());
        invoke(|| dispose_v1(third), b"").unwrap();
    }

    #[test]
    fn snapshot_limits_and_strict_commands_are_recoverable() {
        load();
        let valid = br#"{"ok":true}"#;
        assert!(call(pin_v1, br#"{"ok":false,"ok":true}"#).is_err());
        let first = call(pin_v1, valid).unwrap().as_u64().unwrap() as u32;
        for _ in 1..MAX_HANDLES {
            call(pin_v1, valid).unwrap();
        }
        assert!(call(pin_v1, valid).unwrap_err().contains("limit"));
        assert!(invoke(|| delta_v1(first), br#"{"tags":[],"tags":[]}"#).is_err());
        assert!(invoke(|| resident_v1(first), br#"{"tags":[],"tags":[]}"#).is_err());
        invoke(|| dispose_v1(first), b"").unwrap();
        call(pin_v1, valid).unwrap();
        load();
        SNAPSHOTS.with_borrow(|s| assert_eq!(s.bytes, 0));
    }

    #[test]
    fn repeated_writes_read_the_original_and_restore_on_failure() {
        let mut app = model();
        // The first assignment temporarily breaks the invariant. The second
        // must read the original value, even if the same slot was written.
        app["entities"][0]["transitions"][0]["body"] = json!({
            "set":["ok",{"lit":false},{"set":["ok",
                {"choose":[{"command":"active"},{"entity":"ok"},{"lit":false}]},
                {"ret":"ok"}]}]
        });
        let bytes = crate::package(&app.to_string()).unwrap();
        call(load_v1, bytes.as_bytes()).unwrap();
        let id = call(pin_v1, br#"{"ok":true}"#).unwrap().as_u64().unwrap() as u32;
        let valid = br#"{"tags":[]}"#;
        let invalid = br#"{"tags":[],"active":false}"#;
        for _ in 0..2 {
            assert_eq!(
                invoke(|| delta_v1(id), valid).unwrap()["changes"],
                json!({})
            );
            let error = invoke(|| delta_v1(id), invalid).unwrap_err();
            assert!(error.contains("candidate violates invariant"), "{error}");
            assert_eq!(
                invoke(|| resident_v1(id), valid).unwrap()["after"],
                json!({"ok":true})
            );
        }
        invoke(|| dispose_v1(id), b"").unwrap();
    }

    #[test]
    fn binary_commands_check_bounds_and_restore_the_pinned_row() {
        let mut app = model();
        let action = &mut app["entities"][0]["transitions"][0];
        action["command"] = json!([["active", "flag"], ["note", "text"], ["count", "integer"]]);
        action["body"] = json!({"emit":[{"command":"note"},{"ret":"ok"}]});
        let bytes = crate::package(&app.to_string()).unwrap();
        let revision = call(load_v1, bytes.as_bytes()).unwrap();
        let early = call(pin_v1, br#"{"ok":true}"#).unwrap().as_u64().unwrap() as u32;
        assert!(
            invoke(|| binary_delta_v1(early), b"")
                .unwrap_err()
                .contains("layout")
        );
        invoke(|| dispose_v1(early), b"").unwrap();
        let layout = call(codec_v1, b"").unwrap();
        assert_eq!(layout[0], revision);
        assert_eq!(
            layout[1]["command"],
            app["entities"][0]["transitions"][0]["command"]
        );
        let id = call(pin_v1, br#"{"ok":true}"#).unwrap().as_u64().unwrap() as u32;
        let run = |bytes: &[u8]| {
            BYTES.set(bytes.to_vec());
            let length = binary_delta_v1(id);
            (length, BYTES.with_borrow(Clone::clone))
        };
        let token = "\u{feff}東京🚚".as_bytes();
        let mut frame = vec![1];
        frame.extend((token.len() as u32).to_le_bytes());
        frame.extend(token);
        let mut valid = frame.clone();
        valid.extend(9007199254740991_f64.to_le_bytes());
        for n in 0..valid.len() {
            assert!(run(&valid[..n]).0 < 0);
        }
        for n in [f64::NAN, f64::INFINITY, 1.5, 9007199254740992_f64] {
            let mut invalid = frame.clone();
            invalid.extend(n.to_le_bytes());
            assert!(run(&invalid).0 < 0);
        }
        for (at, byte) in [(0, 2), (5, 255)] {
            let mut invalid = valid.clone();
            invalid[at] = byte;
            assert!(run(&invalid).0 < 0);
        }
        let mut trailing = valid.clone();
        trailing.push(0);
        assert!(run(&trailing).0 < 0);
        let mut expected = vec![1, 0, 0, 0, 0, 1, 0, 0, 0];
        expected.extend(&frame[1..]);
        assert_eq!(run(&valid).1, expected);
        invoke(|| dispose_v1(id), b"").unwrap();
        assert!(run(&valid).0 < 0);
        load();
        assert!(call(codec_v1, b"").unwrap()[1].is_null());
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
