use super::*;

fn fixture() -> Json {
    serde_json::from_str(include_str!("../conversation_vectors.json")).unwrap()
}

fn load(model: &Json) -> Check<Program> {
    let raw = crate::package(&model.to_string())?;
    Ok(Program::load(raw.as_bytes())?.0)
}

fn check_views(p: &Program, s: &Cursor, expected: &Json) {
    assert_eq!(s.status(p), expected["status"]);
    for view in expected["views"].as_array().unwrap() {
        assert_eq!(
            s.view(p, view["role"]["id"].as_str().unwrap()).unwrap(),
            *view
        );
    }
}

#[test]
fn projection_admission_and_replay_match_lean() {
    let v = fixture();
    let p = load(&v["program"]).unwrap();
    for path in v["paths"].as_array().unwrap() {
        let mut s = p.start("t1", 10).unwrap();
        check_views(&p, &s, &path["initial"]);
        for step in path["steps"].as_array().unwrap() {
            let o: Observation = exact(&step["observation"]).unwrap();
            let before = json!(s.record);
            match s.accept(&p, o) {
                Ok(changed) => {
                    assert!(step.get("expected").is_some(), "{step}");
                    assert_eq!(changed, before != json!(s.record));
                    s = p.restore("t1", s.record).unwrap();
                    check_views(&p, &s, &step["expected"]);
                }
                Err(reason) => {
                    assert_eq!(json!(reason), step["error"], "{step}");
                    assert_eq!(before, json!(s.record));
                }
            }
        }
    }
}

#[test]
fn reject_edited_graph_projection_and_requirements() {
    let model = fixture()["program"].take();
    for (path, value) in [
        ("/profile", json!("future")),
        ("/participants/1/steps/0/send", json!([])),
        ("/participants/0/role/revision", json!(2)),
        ("/directions/1/sender/revision", json!(2)),
        ("/directions/1/requires/settlement", json!("commandOnce")),
        ("/directions/1/requires/recovery", json!({"replay":5})),
        ("/phases/0/timeout/0", json!(0)),
        ("/phases/0/choices/0/0/revision", json!(2)),
        ("/phases/0/choices/0/1/enter/phase", json!("unknown")),
        ("/phases/2/forwardFrom/id", json!("tender/decline")),
        ("/phases/2/choices/0/1/enter/phase", json!("offer")),
        ("/initial", json!("review")),
        ("/directions/2/fields", json!([["cents", "text"]])),
    ] {
        let mut bad = model.clone();
        *bad.pointer_mut(path).unwrap() = value;
        assert!(load(&bad).is_err(), "{path}");
    }
}

#[test]
fn restore_rejects_noncanonical_evidence() {
    let fixture = fixture();
    let p = load(&fixture["program"]).unwrap();
    let mut o: Observation = exact(&fixture["paths"][0]["steps"][0]["observation"]).unwrap();
    let mut s = p.start("t1", 10).unwrap();
    assert!(s.accept(&p, o.clone()).unwrap());
    assert!(p.restore("other", s.record.clone()).is_err());
    s.record.history.push(o.clone());
    assert!(p.restore("t1", s.record).is_err());
    o.time_ms = i64::MAX as u64;
    let mut s = p.start("t1", 10).unwrap();
    assert_eq!(s.accept(&p, o), Err(Rejection::Clock));
    assert!(s.record.history.is_empty());
}
