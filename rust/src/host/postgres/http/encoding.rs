//! Compact web JSON escaping used by bounded HTTP views. Measure and send
//! the same bytes, including surrogate pairs and HTML-sensitive characters.
use serde_json::Value as Json;
use std::fmt::Write;

pub(in crate::host::postgres) fn web(value: &Json) -> Vec<u8> {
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

#[test]
fn web_encoding_counts_surrogate_pairs_and_escapes() {
    assert_eq!(
        web(&serde_json::json!("𐀀é+<&\"\\\n\u{1b}")),
        br#""\uD800\uDC00\u00E9\u002B\u003C\u0026\u0022\\\n\u001B""#
    );
}
