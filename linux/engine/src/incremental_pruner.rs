//! Drops objects PDFium re-wrote unchanged from its incremental update
//! section, so signature validators only see real edits. Port of
//! macos/ReaderDeckEngine/IncrementalPruner.swift (see there for the why).
//!
//! PDFium has no dirty tracking: with FPDF_INCREMENTAL it re-writes every
//! object it parsed. The engine also saves a pristine copy of the original
//! incrementally after parsing the same pages (`reference`); PDFium
//! serialises deterministically, so objects byte-identical in both update
//! sections are dropped. Returns None when the input is not in the expected
//! shape; the caller then keeps PDFium's unpruned output.

use std::collections::{BTreeMap, HashMap};

pub struct Section {
    /// object number -> (generation, bytes from "N G obj" up to the next object)
    pub objects: HashMap<u32, (u32, Vec<u8>)>,
    pub trailer: Vec<u8>,
}

pub fn prune(original: &[u8], output: &[u8], reference: &[u8]) -> Option<Vec<u8>> {
    if output.len() <= original.len() || !output.starts_with(original) {
        return None;
    }
    if reference.len() < original.len() || !reference.starts_with(original) {
        return None;
    }
    let out = parse_section(output, original.len())?;
    let reference = parse_section(reference, original.len())?;
    let original_size = last_size(original)?;
    let kept: BTreeMap<u32, &(u32, Vec<u8>)> = out
        .objects
        .iter()
        .filter(|(num, obj)| match reference.objects.get(num) {
            _ if **num >= original_size => true,
            None => true,
            Some(r) => r.0 != obj.0 || trim(&r.1) != trim(&obj.1),
        })
        .map(|(n, o)| (*n, o))
        .collect();
    if kept.is_empty() {
        return Some(original.to_vec());
    }
    if kept.len() == out.objects.len() {
        return Some(output.to_vec());
    }

    let mut result = original.to_vec();
    if let Some(&last) = original.last()
        && last != b'\n'
        && last != b'\r'
    {
        result.push(b'\n');
    }
    let mut offsets: Vec<(u32, u32, usize)> = Vec::new(); // num, gen, offset
    for (num, (generation, bytes)) in &kept {
        offsets.push((*num, *generation, result.len()));
        result.extend_from_slice(trim(bytes));
        result.push(b'\n');
    }
    let xref_offset = result.len();
    let mut xref = String::from("xref\n");
    let mut i = 0;
    while i < offsets.len() {
        let mut j = i;
        while j + 1 < offsets.len() && offsets[j + 1].0 == offsets[j].0 + 1 {
            j += 1;
        }
        xref.push_str(&format!("{} {}\n", offsets[i].0, j - i + 1));
        for o in &offsets[i..=j] {
            xref.push_str(&format!("{:010} {:05} n\r\n", o.2, o.1));
        }
        i = j + 1;
    }
    result.extend_from_slice(xref.as_bytes());
    result.extend_from_slice(b"trailer\n");
    result.extend_from_slice(&out.trailer);
    result.extend_from_slice(format!("\nstartxref\n{xref_offset}\n%%EOF\n").as_bytes());
    Some(result)
}

pub fn parse_section(data: &[u8], start: usize) -> Option<Section> {
    let xref_pos = last_token(b"xref", data, start)?;
    let trailer_pos = last_token(b"trailer", data, xref_pos)?;
    let text = latin1(&data[xref_pos + 4..trailer_pos]);
    let lines: Vec<&str> = text.split(['\n', '\r']).map(str::trim).filter(|l| !l.is_empty()).collect();
    let mut entries: Vec<(u32, usize, u32)> = Vec::new(); // num, offset, gen
    let mut li = 0;
    while li < lines.len() {
        let header: Vec<&str> = lines[li].split(' ').collect();
        li += 1;
        if header.len() != 2 {
            return None;
        }
        let first: u32 = header[0].parse().ok()?;
        let count: u32 = header[1].parse().ok()?;
        for k in 0..count {
            let f: Vec<&str> = lines.get(li)?.split(' ').collect();
            li += 1;
            if f.len() != 3 {
                return None;
            }
            let off: usize = f[0].parse().ok()?;
            let generation: u32 = f[1].parse().ok()?;
            match f[2] {
                "n" => entries.push((first + k, off, generation)),
                "f" if first + k == 0 => {}
                _ => return None,
            }
        }
    }
    if entries.is_empty() || entries.iter().any(|e| e.1 < start || e.1 >= xref_pos) {
        return None;
    }
    entries.sort_by_key(|e| e.1);
    let mut objects = HashMap::new();
    for (k, e) in entries.iter().enumerate() {
        let end = entries.get(k + 1).map_or(xref_pos, |n| n.1);
        let chunk = &data[e.1..end];
        let head = latin1(&chunk[..chunk.len().min(32)]);
        if !head.starts_with(&format!("{} {} obj", e.0, e.2)) {
            return None;
        }
        objects.insert(e.0, (e.2, chunk.to_vec()));
    }
    // trailer dictionary
    let mut p = trailer_pos + 7;
    while p < data.len() && data[p] != b'<' {
        p += 1;
    }
    let mut depth = 0i32;
    let mut q = p;
    while q + 1 < data.len() {
        if data[q] == b'<' && data[q + 1] == b'<' {
            depth += 1;
            q += 2;
            continue;
        }
        if data[q] == b'>' && data[q + 1] == b'>' {
            depth -= 1;
            q += 2;
            if depth == 0 {
                break;
            }
            continue;
        }
        q += 1;
    }
    if depth != 0 || q <= p {
        return None;
    }
    Some(Section { objects, trailer: data[p..q].to_vec() })
}

/// /Size of the last trailer in the file.
pub fn last_size(data: &[u8]) -> Option<u32> {
    let from = data.len().saturating_sub(262_144);
    let tail = &data[from..];
    let mut found = None;
    let mut i = 0;
    while let Some(pos) = find(&tail[i..], b"/Size") {
        let mut k = i + pos + 5;
        let ws_start = k;
        while k < tail.len() && matches!(tail[k], b' ' | b'\t' | b'\r' | b'\n' | b'\x0c' | 0) {
            k += 1;
        }
        let digits = k;
        while k < tail.len() && tail[k].is_ascii_digit() {
            k += 1;
        }
        if k > digits && digits > ws_start {
            found = latin1(&tail[digits..k]).parse().ok();
        }
        i += pos + 5;
    }
    found
}

fn last_token(token: &[u8], b: &[u8], from: usize) -> Option<usize> {
    if b.len() < token.len() {
        return None;
    }
    let mut i = b.len() - token.len();
    loop {
        if i < from {
            return None;
        }
        if &b[i..i + token.len()] == token && (i == 0 || b[i - 1] == b'\n' || b[i - 1] == b'\r') {
            return Some(i);
        }
        if i == 0 {
            return None;
        }
        i -= 1;
    }
}

fn find(hay: &[u8], needle: &[u8]) -> Option<usize> {
    hay.windows(needle.len()).position(|w| w == needle)
}

fn trim(d: &[u8]) -> &[u8] {
    let ws = |b: &u8| matches!(b, b'\n' | b'\r' | b' ' | b'\t');
    let s = d.iter().position(|b| !ws(b)).unwrap_or(d.len());
    let e = d.iter().rposition(|b| !ws(b)).map_or(s, |e| e + 1);
    &d[s..e]
}

pub(crate) fn latin1(b: &[u8]) -> String {
    b.iter().map(|&c| c as char).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rejects_unexpected_input() {
        let a = b"%PDF-1.7\nhello\n".to_vec();
        let mut garbage = a.clone();
        garbage.extend_from_slice(b"garbage");
        assert!(prune(&a, &garbage, &a).is_none());
        assert!(prune(&a, b"other", &a).is_none());
    }

    #[test]
    fn last_size_takes_the_last_trailer() {
        assert_eq!(last_size(b"trailer << /Size 6 >> ... trailer << /Size 12 /Root 1 0 R >>"), Some(12));
        assert_eq!(last_size(b"no size here"), None);
    }
}
