//! Reads the /Encrypt dictionary straight from the file bytes. Port of
//! macos/ReaderDeckEngine/EncryptDictionary.swift: PDFium exposes neither the
//! filter name nor the key length, and nothing at all for files it refuses
//! (Adobe.APS / Adobe.PubSec).

use std::collections::HashMap;
use std::ops::Range;

use crate::incremental_pruner::latin1;
use crate::types::{SecurityFilter, SecurityInfo};

#[derive(Debug, Clone, PartialEq)]
enum Tok {
    DictOpen,
    DictClose,
    Ref,
    Other,
    Name(String),
    Num(f64),
}

pub fn parse(data: &[u8]) -> Option<SecurityInfo> {
    let range = locate(data)?;
    let mut top: HashMap<String, Tok> = HashMap::new();
    let mut cfm: Option<String> = None;
    let mut tok = Tokenizer { b: data, pos: range.start, end: range.end };
    let mut depth = 0;
    let mut pending_key: Option<String> = None;
    let mut last_name: Option<String> = None;
    while let Some(t) = tok.next() {
        match &t {
            Tok::DictOpen => {
                depth += 1;
                if depth > 1 {
                    pending_key = None;
                }
            }
            Tok::DictClose => depth -= 1,
            Tok::Name(v) => {
                if last_name.as_deref() == Some("CFM") && cfm.is_none() {
                    cfm = Some(v.clone());
                }
                if depth == 1 {
                    match pending_key.take() {
                        Some(k) => {
                            top.insert(k, t.clone());
                        }
                        None => pending_key = Some(v.clone()),
                    }
                }
                last_name = Some(v.clone());
                continue;
            }
            _ => {
                if depth == 1
                    && let Some(k) = pending_key.take()
                {
                    top.insert(k, t.clone());
                }
            }
        }
        last_name = None;
        if depth <= 0 {
            break;
        }
    }
    let name = |k: &str| match top.get(k) {
        Some(Tok::Name(v)) => Some(v.clone()),
        _ => None,
    };
    let int = |k: &str| match top.get(k) {
        Some(Tok::Num(v)) => Some(*v as i64),
        _ => None,
    };
    let filter_name = name("Filter")?;
    let v = int("V");
    Some(SecurityInfo {
        filter: SecurityFilter::from_name(&filter_name),
        sub_filter: name("SubFilter"),
        v,
        r: int("R"),
        key_length_bits: int("Length").or(if v == Some(1) { Some(40) } else { None }),
        crypt_filter_method: cfm,
        permissions: int("P"),
        pdfium_revision: None,
    })
}

fn locate(b: &[u8]) -> Option<Range<usize>> {
    let key = b"/Encrypt";
    let mut end = b.len();
    let key_pos = loop {
        let p = last_index_of(b, key, end)?;
        let after = p + key.len();
        if after >= b.len() || is_white(b[after]) || is_delim(b[after]) {
            break p;
        }
        end = p + key.len() - 1;
    };
    let mut tok = Tokenizer { b, pos: key_pos + key.len(), end: b.len().min(key_pos + 200) };
    match tok.next()? {
        Tok::DictOpen => extent(b, tok.pos - 2),
        Tok::Num(num) => {
            let Some(Tok::Num(generation)) = tok.next() else { return None };
            if tok.next() != Some(Tok::Ref) {
                return None;
            }
            let header = format!("{} {} obj", num as i64, generation as i64).into_bytes();
            let mut search = b.len();
            loop {
                let p = last_index_of(b, &header, search)?;
                if p == 0 || is_white(b[p - 1]) {
                    let mut t2 = Tokenizer { b, pos: p + header.len(), end: b.len().min(p + header.len() + 64) };
                    return if t2.next() == Some(Tok::DictOpen) { extent(b, t2.pos - 2) } else { None };
                }
                search = p;
            }
        }
        _ => None,
    }
}

fn extent(b: &[u8], start: usize) -> Option<Range<usize>> {
    let mut tok = Tokenizer { b, pos: start, end: b.len().min(start + 65536) };
    let mut depth = 0;
    loop {
        match tok.next()? {
            Tok::DictOpen => depth += 1,
            Tok::DictClose => {
                depth -= 1;
                if depth == 0 {
                    return Some(start..tok.pos);
                }
            }
            _ => {}
        }
    }
}

/// Last occurrence of `needle` that ends at or before `before`.
fn last_index_of(hay: &[u8], needle: &[u8], before: usize) -> Option<usize> {
    if before < needle.len() {
        return None;
    }
    (0..=before - needle.len()).rev().find(|&i| &hay[i..i + needle.len()] == needle)
}

fn is_white(c: u8) -> bool {
    matches!(c, 0 | 9 | 10 | 12 | 13 | 32)
}

fn is_delim(c: u8) -> bool {
    b"()<>[]{}/%".contains(&c)
}

struct Tokenizer<'a> {
    b: &'a [u8],
    pos: usize,
    end: usize,
}

impl Tokenizer<'_> {
    fn next(&mut self) -> Option<Tok> {
        let (b, end) = (self.b, self.end);
        while self.pos < end {
            let c = b[self.pos];
            if is_white(c) {
                self.pos += 1;
                continue;
            }
            if c == b'%' {
                while self.pos < end && b[self.pos] != 10 && b[self.pos] != 13 {
                    self.pos += 1;
                }
                continue;
            }
            break;
        }
        if self.pos >= end {
            return None;
        }
        match b[self.pos] {
            b'<' => {
                if self.pos + 1 < end && b[self.pos + 1] == b'<' {
                    self.pos += 2;
                    return Some(Tok::DictOpen);
                }
                while self.pos < end && b[self.pos] != b'>' {
                    self.pos += 1;
                }
                self.pos += 1;
                Some(Tok::Other)
            }
            b'>' => {
                if self.pos + 1 < end && b[self.pos + 1] == b'>' {
                    self.pos += 2;
                    return Some(Tok::DictClose);
                }
                self.pos += 1;
                Some(Tok::Other)
            }
            b'[' | b']' => {
                self.pos += 1;
                Some(Tok::Other)
            }
            b'(' => {
                let mut depth = 0;
                while self.pos < end {
                    match b[self.pos] {
                        b'\\' => {
                            self.pos += 2;
                            continue;
                        }
                        b'(' => depth += 1,
                        b')' => {
                            depth -= 1;
                            if depth == 0 {
                                self.pos += 1;
                                break;
                            }
                        }
                        _ => {}
                    }
                    self.pos += 1;
                }
                Some(Tok::Other)
            }
            b'/' => {
                self.pos += 1;
                let s = self.pos;
                while self.pos < end && !is_white(b[self.pos]) && !is_delim(b[self.pos]) {
                    self.pos += 1;
                }
                Some(Tok::Name(latin1(&b[s..self.pos])))
            }
            _ => {
                let s = self.pos;
                while self.pos < end && !is_white(b[self.pos]) && !is_delim(b[self.pos]) {
                    self.pos += 1;
                }
                if self.pos == s {
                    self.pos += 1;
                    return Some(Tok::Other);
                }
                let word = latin1(&b[s..self.pos]);
                if word == "R" {
                    return Some(Tok::Ref);
                }
                Some(word.parse::<f64>().map_or(Tok::Other, Tok::Num))
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_indirect_dictionary_and_ignores_nested_length() {
        let pdf = br"%PDF-1.7
5 0 obj
<< /Filter /Standard /V 4 /R 4 /Length 128 /P -1028
   /CF << /StdCF << /AuthEvent /DocOpen /CFM /AESV2 /Length 16 >> >>
   /StmF /StdCF /StrF /StdCF /O (a\)b) /U <00ff> /EncryptMetadata false >>
endobj
trailer << /Size 6 /Encrypt 5 0 R /Root 1 0 R >>";
        let info = parse(pdf).unwrap();
        assert_eq!(info.filter, SecurityFilter::Standard);
        assert_eq!(info.v, Some(4));
        assert_eq!(info.r, Some(4));
        assert_eq!(info.key_length_bits, Some(128));
        assert_eq!(info.crypt_filter_method.as_deref(), Some("AESV2"));
        assert_eq!(info.permissions, Some(-1028));
        assert_eq!(info.cipher_description(), "AES-128");
    }

    #[test]
    fn direct_dictionary_and_drm_filter() {
        let info = parse(b"trailer << /Encrypt << /Filter /Adobe.APS /SubFilter /x /V 2 >> >>").unwrap();
        assert_eq!(info.filter, SecurityFilter::AdobeAps);
        assert_eq!(info.sub_filter.as_deref(), Some("x"));
    }

    #[test]
    fn unencrypted_and_garbage_return_none() {
        assert!(parse(b"%PDF-1.4 /EncryptMetadata false").is_none());
        assert!(parse(b"/Encrypt 9 0 R").is_none()); // dangling ref
        let garbage: Vec<u8> = (0..5000).map(|i| (i % 251) as u8).collect();
        assert!(parse(&garbage).is_none());
    }
}
