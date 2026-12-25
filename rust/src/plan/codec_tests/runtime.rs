//! Check the portable protocol independently of a particular application.
use super::round_trip;
use crate::plan::{Object, runtime::*, strict};
use serde_json::{Value, json};
use std::collections::BTreeMap;

fn vectors() -> Value {
    serde_json::from_str(include_str!("../runtime_vectors.json")).unwrap()
}

#[cfg(feature = "host")]
#[test]
fn pending_requests_use_optional_reply_layouts() {
    use crate::plan::journal::Pending;
    let data = vectors();
    let requests: Vec<Pending> = round_trip(&data["pending"]);
    assert!(matches!(requests[0], Pending::Request { reply: None, .. }));
    assert!(matches!(
        requests[1],
        Pending::Request { reply: Some(_), .. }
    ));
    let invalid = data["invalidPending"].as_array().unwrap();
    assert_eq!(invalid.len(), 6);
    for effect in invalid {
        assert!(
            serde_json::from_value::<Pending>(effect.clone()).is_err(),
            "{effect}"
        );
    }
}

#[test]
fn preview_decision_and_validation_use_the_lean_shapes() {
    let data = vectors();
    let Preview(before, command) = round_trip(&data["preview"]);
    assert_eq!(command["quantity"], i64::MIN);
    let validated: Validated<Object> = round_trip(&data["validated"]);
    assert_eq!(validated.value["item"], before["sku"]);
    let decision: Decision<Object, Vec<Value>, BTreeMap<String, Address<String>>, String> =
        round_trip(&data["decision"]);
    let layout: PreviewLayout = round_trip(&data["layout"]);
    assert_eq!(layout.version, PREVIEW_VERSION);
    assert!(matches!(&layout.state[0].1, SlotKind::Cases(tokens) if tokens[1] == "μ"));
    let delta: Delta<Object, Vec<Value>, BTreeMap<String, Address<String>>, String> =
        round_trip(&data["delta"]);
    let mut rebuilt = before;
    rebuilt.extend(delta.changes);
    assert_eq!(rebuilt, decision.after);
    assert_eq!(delta.references, decision.references);
    assert_eq!(delta.applied, decision.applied);
    assert_eq!(delta.outcome, decision.outcome);
    assert_eq!(delta.emissions, decision.emissions);
    assert_eq!(decision.references.unwrap()["sku"].id, "λ");
    assert_eq!(decision.emissions, [command]);
    let issues: Issues = round_trip(&data["lines"][2]["body"]);
    assert_eq!(issues.errors[0].path, "/lines/0/a~1b");
    assert!(!issues.truncated);
    assert!(serde_json::from_value::<Preview>(json!([{}, {}, null])).is_err());
}

#[cfg(feature = "host")]
#[test]
fn json_lines_preserve_null_inputs_and_independent_transport_status() {
    let data = vectors();
    let messages: Vec<Message> = round_trip(&data["messages"]);
    assert_eq!(messages[0].body, None);
    assert_eq!(messages[1].body, Some(Value::Null));
    assert_eq!(messages[2].revision.as_deref(), Some("revision"));
    let lines = &data["lines"];
    round_trip::<LineReply<Created>>(&lines[0]);
    let rejected: LineReply<CommandResult> = round_trip(&lines[1]);
    assert_eq!(rejected.status, 200);
    assert!(!rejected.body.applied);
    round_trip::<LineReply<Issues>>(&lines[2]);
    let stale: LineReply<Problem> = round_trip(&lines[3]);
    assert_eq!(stale.body.code, ProblemCode::RevisionMismatch);
    assert_eq!(stale.status, stale.body.code.status());
    let success: LineReply<WorkflowResult> = round_trip(&lines[4]);
    let failed: LineReply<WorkflowResult> = round_trip(&lines[5]);
    assert_eq!(success.body.failed, None);
    assert_eq!(failed.body.failed, Some(true));
    round_trip::<Rejection>(&data["rejection"]);
    for input in [
        r#"["create"]"#,
        r#"{"method":"create","revision":null}"#,
        r#"{"method":"create","id":null}"#,
        r#"{"method":"create","partition":"untrusted"}"#,
        r#"{"method":"create","meth\u006fd":"create"}"#,
        r#"{"method":"send","body":{"items":[{"id":1,"\u0069d":2}]}}"#,
        r#"{"method":"send"} true"#,
    ] {
        assert!(
            strict::request_object::<Message>(input.as_bytes()).is_err(),
            "{input}"
        );
    }
    for reply in [
        json!({"status":65536,"revision":"r","body":{}}),
        json!({"status":200,"body":{}}),
        json!({"status":200,"revision":"r"}),
    ] {
        assert!(serde_json::from_value::<LineReply<Value>>(reply).is_err());
    }
}

#[test]
fn query_inputs_and_complete_results_remain_distinct() {
    let data = vectors();
    type SnapshotInput = Snapshot<Object, BTreeMap<String, Vec<Object>>>;
    let snapshot: SnapshotInput = round_trip(&data["snapshot"]);
    assert_eq!(snapshot.rows["items"].len(), 1);
    assert!(serde_json::from_value::<SnapshotInput>(data["live"].clone()).is_err());
    #[cfg(feature = "host")]
    {
        round_trip::<QueryRequest>(&data["live"]);
        assert!(serde_json::from_value::<QueryRequest>(data["snapshot"].clone()).is_err());
    }
    let results: Vec<QueryResult<Value>> = round_trip(&data["queries"]);
    for (i, result) in results.into_iter().enumerate() {
        assert_eq!(Value::from(result), data["queries"][i]);
    }
    round_trip::<Simulation<Value>>(&data["simulation"]);
    for bad in [
        json!({"error":{"runtime":"sensitive provider message"}}),
        json!({"rows":[],"error":{"empty":"n"}}),
        json!({"error":{"cardinality":["n",-1]}}),
        json!({"error":{"workLimit":1,"extra":true}}),
        json!({"error":[9]}),
    ] {
        assert!(
            serde_json::from_value::<QueryResult<Value>>(bad.clone()).is_err(),
            "{bad}"
        );
    }
}

#[test]
fn structural_codes_match_lean_and_authored_codes_remain_open() {
    let data = vectors();
    let builtins: Vec<InputCode> = round_trip(&data["inputs"]);
    for code in builtins {
        let issue: IssueCode = round_trip(&json!(code));
        assert_eq!(issue, IssueCode::Structural(code));
    }
    let issue: Issue = round_trip(&json!({
        "code": "warehouse.units.positive", "message": "Use positive units.", "path": "/units"
    }));
    assert_eq!(
        issue.code,
        IssueCode::Rule("warehouse.units.positive".into())
    );
}

#[cfg(feature = "host")]
#[test]
fn problems_require_a_known_code_and_are_disjoint_from_rejections() {
    let data = vectors();
    let problem = &data["lines"][3]["body"];
    assert!(serde_json::from_value::<Rejection>(problem.clone()).is_err());
    for invalid in [
        data["rejection"].clone(),
        json!({"error":"unknown entity"}),
        json!({"code":"other","error":"unknown entity"}),
        json!({"code":{"unknownEntity":null},"error":"unknown entity"}),
        json!({"code":"unknownEntity","error":"missing","trace":"private"}),
        json!({"code":"unknownEntity","error":{"workLimit":1}}),
    ] {
        assert!(serde_json::from_value::<Problem>(invalid).is_err());
    }
}

#[test]
fn fractions_reach_validation_without_weakening_exact_artifacts() {
    let body = br#"{"qty":1.5}"#;
    assert_eq!(strict::request(body).unwrap()["qty"], 1.5);
    assert!(serde_json::from_slice::<strict::Exact>(body).is_err());
}
