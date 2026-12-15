//! Every boundary rejects duplicate keys. Exact artifacts and journal deliveries
//! also reject floating-point tokens. Commands retain them for field diagnostics.
//! Serde's normal recursion limit still applies.
use serde::de::{
    self, Deserialize, DeserializeOwned, DeserializeSeed, Deserializer, MapAccess, SeqAccess,
    Visitor,
};
use serde_json::{Map, Value};
use std::fmt;

pub(crate) struct Exact(pub(crate) Value);

impl<'de> Deserialize<'de> for Exact {
    fn deserialize<D: Deserializer<'de>>(d: D) -> Result<Self, D::Error> {
        d.deserialize_any(Tree {
            allow_fraction: false,
        })
        .map(Exact)
    }
}

/// Reject repeated keys at every depth before choosing a value. Commands
/// keep fractional numbers as floats so shape validation can report the
/// original field path. They can never satisfy an integer contract.
pub(crate) fn request(bytes: &[u8]) -> serde_json::Result<Value> {
    let mut de = serde_json::Deserializer::from_slice(bytes);
    let value = Tree {
        allow_fraction: true,
    }
    .deserialize(&mut de)?;
    de.end()?;
    Ok(value)
}

/// Serde also accepts a positional sequence for a named struct. A message
/// or a query invocation must be a JSON object even when every field fits.
pub(crate) fn request_object<T: DeserializeOwned>(bytes: &[u8]) -> serde_json::Result<T> {
    let value = request(bytes)?;
    if !value.is_object() {
        return Err(de::Error::custom("expected a request object"));
    }
    serde_json::from_value(value)
}

#[derive(Clone, Copy)]
struct Tree {
    allow_fraction: bool,
}

impl<'de> DeserializeSeed<'de> for Tree {
    type Value = Value;

    fn deserialize<D: Deserializer<'de>>(self, d: D) -> Result<Value, D::Error> {
        d.deserialize_any(self)
    }
}

impl<'de> Visitor<'de> for Tree {
    type Value = Value;

    fn expecting(&self, f: &mut fmt::Formatter) -> fmt::Result {
        f.write_str(if self.allow_fraction {
            "JSON with unique keys"
        } else {
            "JSON with unique keys and exact integers"
        })
    }

    fn visit_unit<E>(self) -> Result<Value, E> {
        Ok(Value::Null)
    }

    fn visit_bool<E>(self, v: bool) -> Result<Value, E> {
        Ok(v.into())
    }

    fn visit_i64<E>(self, v: i64) -> Result<Value, E> {
        Ok(v.into())
    }

    fn visit_u64<E>(self, v: u64) -> Result<Value, E> {
        Ok(v.into())
    }

    fn visit_f64<E: de::Error>(self, v: f64) -> Result<Value, E> {
        if self.allow_fraction {
            Ok(v.into())
        } else {
            Err(E::invalid_type(de::Unexpected::Float(v), &self))
        }
    }

    fn visit_str<E>(self, v: &str) -> Result<Value, E> {
        Ok(v.into())
    }

    fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Value, A::Error> {
        let mut values = vec![];
        while let Some(v) = seq.next_element_seed(self)? {
            values.push(v);
        }
        Ok(Value::Array(values))
    }

    fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<Value, A::Error> {
        let mut values = Map::new();
        while let Some(key) = map.next_key::<String>()? {
            if values.contains_key(&key) {
                return Err(de::Error::custom(format!("duplicate property '{key}'")));
            }
            values.insert(key, map.next_value_seed(self)?);
        }
        Ok(Value::Object(values))
    }
}
