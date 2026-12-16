//! Two wire projections of the same correlated query. The contract applies
//! limits to each final response separately, including web JSON escaping.
use super::{error, wire};
use axum::{
    http::StatusCode as Code,
    response::{IntoResponse, Response},
};
use serde_json::{Value as Json, json};
use std::fmt::Write;

fn web(value: &Json) -> Vec<u8> {
    let raw = value.to_string();
    let mut result = String::with_capacity(raw.len());
    let mut chars = raw.chars();
    while let Some(ch) = chars.next() {
        match ch {
            '\\' => match chars.next().expect("complete JSON escape") {
                '"' => result.push_str("\\u0022"),
                'u' => {
                    result.push_str("\\u");
                    for digit in chars.by_ref().take(4) {
                        result.push(digit.to_ascii_uppercase());
                    }
                }
                escaped => {
                    result.push('\\');
                    result.push(escaped);
                }
            },
            '&' | '\'' | '+' | '<' | '>' | '\x60' | '\u{7f}'.. => {
                for unit in ch.encode_utf16(&mut [0; 2]) {
                    write!(result, "\\u{unit:04X}").unwrap();
                }
            }
            _ => result.push(ch),
        }
    }
    result.into_bytes()
}

#[derive(serde::Deserialize)]
struct Order {
    id: String,
    status: String,
    reservations: Vec<Line>,
}
#[derive(serde::Deserialize)]
struct Line {
    id: String,
    sku: String,
    quantity: i32,
    stock: Stock,
}
#[derive(serde::Deserialize)]
struct Stock {
    available: i32,
}

pub enum View {
    Details,
    Availability,
}

pub fn render(mut rows: Vec<Json>, view: View) -> Result<Response, String> {
    let Some(row) = rows.pop() else {
        return Ok(Code::NOT_FOUND.into_response());
    };
    if !rows.is_empty() {
        return Err("duplicate order".into());
    }
    let mut order: Order = serde_json::from_value(row).map_err(|e| e.to_string())?;
    let too_large = || error(Code::UNPROCESSABLE_ENTITY, "ReadResultTooLarge");
    if order.reservations.len() > 1000 {
        return Ok(too_large());
    }
    order
        .reservations
        .sort_unstable_by(|a, b| a.id.encode_utf16().cmp(b.id.encode_utf16()));
    let name = match view {
        View::Details => "id",
        View::Availability => "reservationId",
    };
    let lines:Vec<_>=order.reservations.into_iter().map(|r|
        json!({(name):r.id,"sku":r.sku,"quantity":r.quantity,"availableStock":r.stock.available})).collect();
    let value = match view {
        View::Details => json!({"id":order.id,"status":order.status,"reservations":lines}),
        View::Availability => Json::Array(lines),
    };
    let bytes = web(&value);
    Ok(if bytes.len() > 1_000_000 {
        too_large()
    } else {
        wire(Code::OK, bytes)
    })
}

#[test]
fn web_encoding_counts_surrogate_pairs_and_escapes() {
    assert_eq!(
        web(&json!("𐀀é+<&\"\\\n\u{1b}")),
        br#""\uD800\uDC00\u00E9\u002B\u003C\u0026\u0022\\\n\u001B""#
    );
}
