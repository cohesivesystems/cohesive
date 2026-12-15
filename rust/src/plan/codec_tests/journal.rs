//! Lean-generated shapes are independent of journal admission. Live histories
//! must also pass the replay and compaction suites in Tests/DurablePacking.py.
use super::round_trip;
use crate::plan::journal::{
    Action, COMPACTED, Cursor, Delivery, Event, FORMAT, History, ScheduleDelivery, ScheduleJournal,
    WaitObservation,
};
use serde_json::{Value, json};

fn vectors() -> Value {
    serde_json::from_str(include_str!("../journal_vectors.json")).unwrap()
}

#[test]
fn schedule_observations_and_keyed_deliveries_round_trip() {
    let v = vectors();
    let schedule: ScheduleJournal = round_trip(&v["schedule"]);
    let offer: ScheduleDelivery = round_trip(&v["offer"]);
    assert!(offer.revision.is_none());
    assert_eq!(offer.record.action, schedule.history[0].action);
    assert_eq!(
        schedule.history.last().unwrap().action,
        Action::Clock(i64::MIN)
    );
    let deliveries: Vec<Delivery> = round_trip(&v["deliveries"]);
    assert!(matches!(
        deliveries[4],
        Delivery::Resume {
            observation: WaitObservation::Continue,
            ..
        }
    ));
    assert!(matches!(
        deliveries[6],
        Delivery::Resume {
            observation: WaitObservation::Delivered { at: 20, .. },
            ..
        }
    ));
}

#[test]
fn history_preserves_omitted_extensions_and_position_tuples() {
    let v = vectors();
    let original: History = round_trip(&v["original"]);
    let compacted: History = round_trip(&v["compacted"]);
    assert_eq!(original.format, FORMAT);
    assert!(original.checkpoint.is_none());
    let Event::Resolved(out) = &original.events[5] else {
        panic!("missing reply")
    };
    assert_eq!(out.replies[0].0, 0);
    assert!(!out.replies[0].2);
    assert!(out.waits.is_none());
    assert_eq!(compacted.format, COMPACTED);
    let cp = compacted.checkpoint.unwrap();
    assert_eq!(cp.covered, 32);
    let Cursor::Children { steps, .. } = &cp.instances[2].1 else {
        panic!("missing dispatch")
    };
    assert_eq!(steps[0], (None, None));
    assert_eq!(steps[1].1, Some(10));
}

#[test]
fn live_evidence_cannot_select_a_successor_or_supply_derived_results() {
    let v = vectors();
    for field in ["next", "result", "replies"] {
        let mut offer = v["deliveries"][6].clone();
        offer["resume"][field] = json!("forged");
        assert!(serde_json::from_value::<Delivery>(offer).is_err());
    }
    let mut bad = v["offer"].clone();
    bad["record"]["phase"] = json!("confirmed");
    assert!(serde_json::from_value::<ScheduleDelivery>(bad).is_err());
}

#[test]
fn malformed_replay_fields_fail_before_execution() {
    let v = vectors();
    for (path, invalid) in [
        ("/events/2/resolved/waits", Value::Null),
        ("/events/3/resolved/resume", Value::Null),
        ("/events/3/resolved/waits/0/1/timer/dueAt", json!(u64::MAX)),
        ("/events/3/resolved/position", json!(-1)),
        ("/events/5/resolved/replies/0", json!([0, "done"])),
        (
            "/events/5/resolved/replies/0",
            json!([0, "done", false, true]),
        ),
    ] {
        let mut bad = v["original"].clone();
        *bad.pointer_mut(path).unwrap() = invalid;
        assert!(serde_json::from_value::<History>(bad).is_err(), "{path}");
    }
    for key in ["result", "position"] {
        let mut bad = v["original"].clone();
        bad["events"][2]["resolved"]
            .as_object_mut()
            .unwrap()
            .remove(key);
        assert!(serde_json::from_value::<History>(bad).is_err(), "{key}");
    }
    let mut bad = v["original"].clone();
    bad["checkpoint"] = Value::Null;
    assert!(serde_json::from_value::<History>(bad).is_err());
}
