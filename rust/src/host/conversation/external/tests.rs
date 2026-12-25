//! A second transport exercises the same generated mailbox contract without
//! any HTTP or database. The host must trust the profile independently.
use super::*;

struct InProcess(Json);

impl ProtocolChannel for InProcess {
    fn exchange<'a>(
        &'a self,
        endpoint: &'a str,
        _: &'a str,
        request: Vec<u8>,
    ) -> BoxFuture<'a, Result<Vec<u8>>> {
        Box::pin(async move {
            let mut reply = self.0.clone();
            reply["request"] = serde_json::from_slice(&request).unwrap();
            match endpoint {
                "stall" => return std::future::pending().await,
                "other" => reply["request"]["instanceId"] = json!("foreign"),
                "oversize" => return Ok(vec![0; conversation::REPLY_LIMIT + 1]),
                _ => {}
            }
            Ok(reply.to_string().into_bytes())
        })
    }
}

#[tokio::test]
async fn extension_requires_evidence_and_exact_reply_within_budget() {
    let mut fixture: Json =
        serde_json::from_str(include_str!("../../../plan/mailbox_vectors.json")).unwrap();
    let mut profile: Json = serde_json::from_str(conversation::LOOPBACK_HTTP).unwrap();
    profile["provider"]["id"] = json!("test/local");
    let spec = json!({
        "protocol":fixture["program"],"role":fixture["cases"][0]["reply"]["request"]["role"],
        "endpoint":"test", "timeoutMs":100,
        "channel":{"profile":profile,"settings":{}}
    });
    let bytes = crate::package(&spec.to_string()).unwrap();
    assert!(
        ProtocolParticipant::load(bytes.as_bytes())
            .err()
            .unwrap()
            .contains("unavailable adapter")
    );
    let mut channels = ProtocolChannels::empty().unwrap();
    let mut small = profile.clone();
    small["capabilities"]["replyBytes"] = json!(1);
    assert_eq!(
        channels
            .register(&small.to_string(), |_: Json| Ok(InProcess(Json::Null)))
            .unwrap_err(),
        "adapter test/local@1: protocol.insufficientChannel"
    );
    let response = fixture["cases"][0]["reply"].take();
    channels
        .register(&profile.to_string(), move |_: Json| {
            Ok(InProcess(response.clone()))
        })
        .unwrap();
    let mut role = ProtocolParticipant::load_with(bytes.as_bytes(), &channels).unwrap();
    let request = role
        .runtime
        .program
        .request("t1", &role.role, None)
        .unwrap();
    let reply = role.exchange("ok", "", request.clone()).await.unwrap();
    role.runtime
        .program
        .validate_reply("t1", &role.role, &reply)
        .unwrap();
    for (endpoint, reason) in [
        ("other", "protocol.unmatchedReply"),
        ("oversize", "protocol.oversize"),
        ("stall", "protocol.exchangeTimeout"),
    ] {
        assert_eq!(
            role.exchange(endpoint, "", request.clone())
                .await
                .unwrap_err(),
            reason
        );
    }
    // The built-in client never sends credentials to arbitrary destinations.
    role.transport = Box::new(http::Http);
    for endpoint in [
        "example.com:80",
        "192.0.2.1:80",
        "127.0.0.1:0",
        "http://localhost/",
    ] {
        assert_eq!(
            role.exchange(endpoint, "test", request.clone())
                .await
                .unwrap_err(),
            "protocol.expectedLoopback"
        );
    }
}
