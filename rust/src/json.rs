//! 저장된 값과 JSON
use std::collections::HashMap;
use windows::Data::Json::{IJsonValue, JsonValue, JsonValueType};
use windows::core::Interface;

#[derive(Clone, Debug, PartialEq)]
pub enum V { Null, Bool(bool), Num(f64), Str(String), List(Vec<V>), Map(Map) }
pub type Map = HashMap<String, V>;

impl From<bool> for V { fn from(v: bool) -> V { V::Bool(v) } }
impl From<f64> for V { fn from(v: f64) -> V { V::Num(v) } }
impl From<i32> for V { fn from(v: i32) -> V { V::Num(v as f64) } }
impl From<&str> for V { fn from(v: &str) -> V { V::Str(v.into()) } }
impl From<String> for V { fn from(v: String) -> V { V::Str(v) } }
impl From<Map> for V { fn from(v: Map) -> V { V::Map(v) } }
impl From<Vec<V>> for V { fn from(v: Vec<V>) -> V { V::List(v) } }
#[macro_export]
macro_rules! map { ($($k:literal: $v:expr),* $(,)?) => { $crate::json::Map::from([$(($k.to_string(), $crate::json::V::from($v))),*]) } }

impl V {
    pub fn num(&self) -> Option<f64> {
        match self { V::Num(n) => Some(*n), V::Bool(b) => Some(*b as i32 as f64), V::Str(s) => s.trim().parse().ok(), _ => None }.filter(|n: &f64| !n.is_nan())
    }
    pub fn truthy(&self) -> bool { match self { V::Null => false, V::Bool(b) => *b, V::Num(n) => *n != 0.0, V::Str(s) => !s.is_empty(), _ => true } }
    pub fn string(&self) -> String { match self { V::Str(s) => s.clone(), V::Num(n) => n.to_string(), V::Bool(b) => if *b { "True" } else { "False" }.into(), _ => String::new() } }
    pub fn list(&self) -> Vec<V> { match self { V::List(l) => l.clone(), V::Null => vec![], V::Str(s) if s.is_empty() => vec![], v => vec![v.clone()] } }
    pub fn map(&self) -> Option<&Map> { if let V::Map(m) = self { Some(m) } else { None } }

    pub fn write(&self) -> String {
        match self {
            V::Null => "null".into(),
            V::Bool(b) => b.to_string(),
            V::Num(n) => if n.is_finite() { n.to_string() } else { "0".into() },
            V::Str(s) => quote(s),
            V::List(l) => format!("[{}]", l.iter().map(V::write).collect::<Vec<_>>().join(",")),
            V::Map(m) => { let mut k: Vec<_> = m.iter().collect(); k.sort_by_key(|k| k.0); format!("{{{}}}", k.iter().map(|(k, v)| format!("{}:{}", quote(k), v.write())).collect::<Vec<_>>().join(",")) }
        }
    }
}
fn quote(s: &str) -> String {
    let mut o = String::from("\"");
    for c in s.chars() { match c { '"' => o += "\\\"", '\\' => o += "\\\\", c if (c as u32) < 32 => o += &format!("\\u{:04x}", c as u32), c => o.push(c) } }
    o + "\""
}

pub fn parse(text: &str) -> Option<V> { convert(&JsonValue::Parse(&text.into()).ok()?.cast().ok()?, 0) }
fn convert(v: &IJsonValue, depth: u32) -> Option<V> {
    if depth > 64 { return None; }
    Some(match v.ValueType().ok()? {
        JsonValueType::Boolean => V::Bool(v.GetBoolean().ok()?),
        JsonValueType::Number => V::Num(v.GetNumber().ok()?),
        JsonValueType::String => V::Str(v.GetString().ok()?.to_string_lossy()),
        JsonValueType::Array => V::List(v.GetArray().ok()?.into_iter().map(|i| convert(&i, depth + 1)).collect::<Option<_>>()?),
        JsonValueType::Object => V::Map(v.GetObject().ok()?.into_iter().map(|p| Some((p.Key().ok()?.to_string_lossy(), convert(&p.Value().ok()?, depth + 1)?))).collect::<Option<_>>()?),
        _ => V::Null,
    })
}
