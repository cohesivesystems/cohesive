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

#[test]
fn mailbox_confirmation_matches_lean_and_keeps_pending_on_failure() {
    let fixture: Json = serde_json::from_str(include_str!("../mailbox_vectors.json")).unwrap();
    for case in fixture["cases"].as_array().unwrap() {
        let mut mailbox: Mailbox = exact(&case["before"]).unwrap();
        let reply: SyncReply = exact(&case["reply"]).unwrap();
        let expected = &case["expected"];
        match mailbox.confirm(reply) {
            Ok(changed) => {
                assert_eq!(json!(mailbox), expected["after"]);
                assert_eq!(changed, case["before"] != expected["after"]);
            }
            Err(e) => {
                assert_eq!(json!(e), expected["error"]);
                assert_eq!(json!(mailbox), case["before"]);
            }
        }
    }
}

#[test]
fn independent_bindings_and_incident_messages_are_checked() {
    let f: Json = serde_json::from_str(include_str!("../mailbox_vectors.json")).unwrap();
    let model = &f["program"];
    let mut p = load(model).unwrap();
    for (path, value) in [
        ("/mailboxes", json!([])),
        ("/mailboxes/0/role/revision", json!(9)),
        ("/mailboxes/0/publication/resource", json!("journal")),
        ("/mailboxes/0/publication/resource", json!("remote")),
        ("/mailboxes/0/publication/resource", json!("bad-name")),
        ("/mailboxes/0/role", model["mailboxes"][1]["role"].clone()),
    ] {
        let mut bad = model.clone();
        *bad.pointer_mut(path).unwrap() = value;
        assert!(load(&bad).is_err(), "{path}");
    }
    // The synthetic fixture uses the short pin "pin" for readability.
    p.pin = "pin".into();
    let ack = &f["cases"][2]["reply"];
    let role = ack["view"]["role"]["id"].as_str().unwrap();
    p.validate_reply("t1", role, &exact(ack).unwrap()).unwrap();
    for (path, value) in [
        ("/request/role/revision", json!(2)),
        ("/view/messages/0/ticket/position", json!(1)),
        ("/view/messages/0/input/message/payload/cents", json!("bad")),
        ("/view/receive", json!([{"id":"unknown","revision":1}])),
        (
            "/view/messages/0/input/message/flow/id",
            json!("tender/counter"),
        ),
        ("/view/role/id", json!("freight/carrier")),
        ("/view/messages/0/ticket/instanceId", json!("elsewhere")),
    ] {
        let mut bad = ack.clone();
        *bad.pointer_mut(path).unwrap() = value;
        assert!(
            p.validate_reply("t1", role, &exact(&bad).unwrap()).is_err(),
            "{path}"
        );
    }
}

#[test]
fn exchange_frame_limits_apply_before_publication() {
    let f: Json = serde_json::from_str(include_str!("../mailbox_vectors.json")).unwrap();
    let p = load(&f["program"]).unwrap();
    let role = f["cases"][0]["reply"]["view"]["role"]["id"]
        .as_str()
        .unwrap();
    // A raw intent can fit the input bound but become too large inside a poll.
    let mut intent: Intent = exact(&f["cases"][1]["before"]["pending"]).unwrap();
    let padding = REQUEST_LIMIT - serde_json::to_vec(&intent).unwrap().len() - 1;
    let Input::Message(Message { id, .. }) = &mut intent.input else {
        panic!()
    };
    id.push_str(&"i".repeat(padding));
    assert!(serde_json::to_vec(&intent).unwrap().len() < REQUEST_LIMIT);
    let mut mailbox: Mailbox = exact(&f["cases"][0]["expected"]["after"]).unwrap();
    assert_eq!(
        p.stage("t1", role, &mut mailbox, intent).unwrap_err(),
        "protocol.oversize"
    );
    assert!(mailbox.pending.is_none());
    let cursor = p.start(&"t".repeat(REPLY_LIMIT / 2), 10).unwrap();
    assert_eq!(p.check_views(&cursor).unwrap_err(), "protocol.oversize");
}

#[cfg(unix)]
#[test]
fn workflow_spends_only_its_own_turn_and_preserves_typed_address() {
    let f: Json = serde_json::from_str(include_str!("../mailbox_vectors.json")).unwrap();
    let program = load(&f["program"]).unwrap();
    let mut mailbox: Mailbox = exact(&f["cases"][7]["before"]).unwrap();
    mailbox.pending = None;
    mailbox.settlements = Some(vec![vec![json!({"workflow":"review"})]]);
    let view = &mut mailbox.latest.as_mut().unwrap().view;
    let counter = view.send[0].clone();
    let decline = view.send[1].clone();
    let address = Box::new(ReplyRoute {
        protocol: program.target.clone(),
        message: counter.clone(),
        registration: "wait-1".into(),
    });
    let Input::Message(request) = &mut view.messages[0].input else {
        panic!()
    };
    request.reply_to = Some(address.clone());
    let payload = json!({"cents":21000});
    assert!(
        mailbox
            .workflow_reply(0, "other", &counter, &payload, "e")
            .is_err()
    );
    let response = mailbox
        .workflow_reply(0, "review", &counter, &payload, "e")
        .unwrap()
        .unwrap();
    let Input::Message(message) = &response.input else {
        panic!()
    };
    assert_eq!(message.in_reply_to, Some(address));
    let alternative = mailbox
        .workflow_reply(0, "review", &decline, &json!({"reason":"margin"}), "e")
        .unwrap()
        .unwrap();
    assert!(matches!(
        alternative.input,
        Input::Message(Message {
            in_reply_to: None,
            ..
        })
    ));
    assert!(
        program
            .stage("t1", "freight/carrier", &mut mailbox, response)
            .unwrap()
    );
    mailbox
        .latest
        .as_mut()
        .unwrap()
        .view
        .ticket
        .as_mut()
        .unwrap()
        .position += 1;
    assert!(
        mailbox
            .workflow_reply(0, "review", &counter, &payload, "e")
            .unwrap()
            .is_none()
    );
}

#[cfg(unix)]
#[test]
fn only_the_addressed_next_occurrence_can_resolve_a_turn() {
    let f: Json = serde_json::from_str(include_str!("../mailbox_vectors.json")).unwrap();
    let mailbox: Mailbox = exact(&f["cases"][7]["before"]).unwrap();
    let mut reply = mailbox.latest.unwrap();
    let echo = &mut reply.view.messages[0];
    let mut sent = Intent {
        ticket: echo.ticket.clone(),
        input: echo.input.clone(),
    };
    let counter = reply.view.send[0].clone();
    sent.expect_reply(&counter).unwrap();
    echo.input = sent.input.clone();
    assert!(matches!(sent.progress(&reply), Ok(TurnProgress::Waiting)));
    reply.position += 1;
    // A hidden decision or timeout has consumed the ticket.
    assert!(matches!(sent.progress(&reply), Ok(TurnProgress::Missed)));
    let mut answer = Observation {
        ticket: reply.view.ticket.clone().unwrap(),
        time_ms: 30,
        input: Input::Message(Message {
            id: "response".into(),
            sender: reply.view.role.clone(),
            flow: counter,
            payload: json!({"cents": 20000}),
            reply_to: None,
            in_reply_to: Some(Box::new(sent.registration().unwrap().clone())),
        }),
    };
    reply.view.messages.push(answer.clone());
    assert!(matches!(sent.progress(&reply), Ok(TurnProgress::Received(o)) if o == &answer));
    answer.ticket.instance_id.push('2');
    assert!(sent.answer(&answer).is_err());
    answer.ticket = reply.view.ticket.clone().unwrap();
    answer.ticket.position += 1;
    assert!(sent.answer(&answer).is_err());
    let Input::Message(m) = &mut reply.view.messages[1].input else {
        panic!()
    };
    m.in_reply_to.as_mut().unwrap().registration = "earlier".into();
    assert!(matches!(sent.progress(&reply), Err(e) if e == "participant.wrongReply"));
    reply.view.messages.clear();
    assert!(matches!(sent.progress(&reply), Err(e) if e == "participant.missingEcho"));
    reply.request.pending = Some(sent.clone());
    reply.rejection = Some(Rejection::Stale);
    assert!(matches!(sent.progress(&reply), Ok(TurnProgress::Missed)));
}
