//! Text of an e-mail saved as `.eml` (RFC 5322 with MIME): the subject, sender and recipients (encoded words such
//! as `=?UTF-8?B?...?=` decoded), the body (quoted-printable and base64 decoded, each part in its character set,
//! HTML turned into text, of "plain text or HTML" alternatives only one), forwarded messages inside it, and the
//! names of the attachments (their contents are not read).

use super::extract::{cp1252_text, html_to_text};

/// Most nested parts followed.
const MAX_DEPTH: usize = 12;
/// Most text kept from one message.
const MAX_TEXT: usize = 32 << 20;

pub fn eml_text(bytes: &[u8]) -> String {
    let mut out = String::new();
    let mut attachments = Vec::new();
    part(bytes, 0, true, &mut out, &mut attachments);
    if !attachments.is_empty() {
        out.push_str("\nAttachments: ");
        out.push_str(&attachments.join(", "));
        out.push('\n');
    }
    if out.len() > MAX_TEXT {
        let mut end = MAX_TEXT;
        while !out.is_char_boundary(end) {
            end -= 1;
        }
        out.truncate(end);
    }
    out
}

/// Headers and body of a message or part.
fn split_head(b: &[u8]) -> (&[u8], &[u8]) {
    // A part with no headers starts with its blank line.
    if b.starts_with(b"\r\n") {
        return (&[], &b[2..]);
    }
    if b.starts_with(b"\n") {
        return (&[], &b[1..]);
    }
    let crlf = find(b, b"\r\n\r\n").map(|i| (i, i + 4));
    let lf = find(b, b"\n\n").map(|i| (i, i + 2));
    match (crlf, lf) {
        (Some(a), Some(c)) => {
            let (h, body) = if a.0 < c.0 { a } else { c };
            (&b[..h], &b[body..])
        }
        (Some((h, body)), None) | (None, Some((h, body))) => (&b[..h], &b[body..]),
        (None, None) => (b, &[]),
    }
}

fn find(hay: &[u8], needle: &[u8]) -> Option<usize> {
    hay.windows(needle.len()).position(|w| w == needle)
}

/// Headers as (lower-case name, unfolded value).
fn headers(head: &[u8]) -> Vec<(String, String)> {
    let text = match std::str::from_utf8(head) {
        Ok(s) => s.to_owned(),
        Err(_) => cp1252_text(head),
    };
    let mut out: Vec<(String, String)> = Vec::new();
    for line in text.split('\n') {
        let line = line.trim_end_matches('\r');
        if line.starts_with([' ', '\t']) {
            if let Some((_, v)) = out.last_mut() {
                v.push(' ');
                v.push_str(line.trim());
            }
        } else if let Some((name, value)) = line.split_once(':') {
            out.push((name.trim().to_ascii_lowercase(), value.trim().to_owned()));
        }
    }
    out
}

fn header<'a>(hs: &'a [(String, String)], name: &str) -> Option<&'a str> {
    hs.iter().find(|(n, _)| n == name).map(|(_, v)| v.as_str())
}

/// One section of a parameter value: its number, whether it is percent-encoded, and its text.
type Section = (u32, bool, String);

/// "text/plain; charset=utf-8; name*=..." as ("text/plain", [("charset", "utf-8"), ...]); RFC 2231 continued and
/// encoded parameters (`name*0*=utf-8''...`) are joined and decoded.
fn params(value: &str) -> (String, Vec<(String, String)>) {
    let mut parts = Vec::new();
    let mut cur = String::new();
    let mut quoted = false;
    let mut chars = value.chars();
    while let Some(c) = chars.next() {
        match c {
            '"' => quoted = !quoted,
            '\\' if quoted => {
                if let Some(n) = chars.next() {
                    cur.push(n);
                }
            }
            ';' if !quoted => parts.push(std::mem::take(&mut cur)),
            c => cur.push(c),
        }
    }
    parts.push(cur);
    let mime = parts
        .first()
        .map(|p| p.trim().to_ascii_lowercase())
        .unwrap_or_default();
    // name -> (sections: (number, encoded, value))
    let mut raw: Vec<(String, Vec<Section>)> = Vec::new();
    for p in parts.iter().skip(1) {
        let Some((k, v)) = p.split_once('=') else {
            continue;
        };
        let k = k.trim().to_ascii_lowercase();
        let v = v.trim().to_owned();
        let (base, rest) = match k.split_once('*') {
            Some((b, r)) => (b.to_owned(), Some(r.to_owned())),
            None => (k.clone(), None),
        };
        let (num, encoded) = match rest.as_deref() {
            None => (0, false),
            Some("") => (0, true),
            Some(r) => {
                let enc = r.ends_with('*');
                (r.trim_end_matches('*').parse().unwrap_or(0), enc)
            }
        };
        match raw.iter_mut().find(|(n, _)| *n == base) {
            Some((_, secs)) => secs.push((num, encoded, v)),
            None => raw.push((base, vec![(num, encoded, v)])),
        }
    }
    let out = raw
        .into_iter()
        .map(|(name, mut secs)| {
            secs.sort_by_key(|s| s.0);
            let mut charset = String::new();
            let mut bytes = Vec::new();
            for (k, (_, encoded, v)) in secs.iter().enumerate() {
                if *encoded {
                    let mut v = v.as_str();
                    if k == 0 {
                        // charset'language'value
                        let mut it = v.splitn(3, '\'');
                        if let (Some(cs), Some(_), Some(rest)) = (it.next(), it.next(), it.next()) {
                            charset = cs.to_owned();
                            v = rest;
                        }
                    }
                    bytes.extend(percent(v));
                } else {
                    bytes.extend_from_slice(v.as_bytes());
                }
            }
            let value = if charset.is_empty() {
                decode_words(&String::from_utf8_lossy(&bytes))
            } else {
                decode_charset(&bytes, &charset)
            };
            (name, value)
        })
        .collect();
    (mime, out)
}

fn param<'a>(ps: &'a [(String, String)], name: &str) -> Option<&'a str> {
    ps.iter().find(|(n, _)| n == name).map(|(_, v)| v.as_str())
}

fn percent(s: &str) -> Vec<u8> {
    let b = s.as_bytes();
    let mut out = Vec::with_capacity(b.len());
    let mut i = 0;
    while i < b.len() {
        if b[i] == b'%' && i + 2 < b.len() {
            if let Some(v) = hex(b[i + 1], b[i + 2]) {
                out.push(v);
                i += 3;
                continue;
            }
        }
        out.push(b[i]);
        i += 1;
    }
    out
}

fn hex(a: u8, b: u8) -> Option<u8> {
    let d = |c: u8| (c as char).to_digit(16);
    Some((d(a)? * 16 + d(b)?) as u8)
}

/// Text in a named character set; unknown names are read as UTF-8 when valid, else Windows-1252.
fn decode_charset(b: &[u8], charset: &str) -> String {
    let label = charset.trim().trim_matches('"');
    // RFC 2231 allows a language after '*': "utf-8*en".
    let label = label.split('*').next().unwrap_or(label);
    match encoding_rs::Encoding::for_label(label.as_bytes()) {
        Some(enc) => enc.decode_without_bom_handling(b).0.into_owned(),
        None => guess(b),
    }
}

fn guess(b: &[u8]) -> String {
    match std::str::from_utf8(b) {
        Ok(s) => s.to_owned(),
        Err(_) => cp1252_text(b),
    }
}

/// Decodes RFC 2047 encoded words (`=?charset?B?...?=`, `=?charset?Q?...?=`); spaces between two encoded words go.
pub(crate) fn decode_words(s: &str) -> String {
    if !s.contains("=?") {
        return s.to_owned();
    }
    let mut out = String::with_capacity(s.len());
    let mut rest = s;
    let mut last_was_word = false;
    while let Some(at) = rest.find("=?") {
        let before = &rest[..at];
        let decoded = (|| {
            let body = &rest[at + 2..];
            let q1 = body.find('?')?;
            let charset = &body[..q1];
            let enc = body.get(q1 + 1..q1 + 2)?;
            if body.get(q1 + 2..q1 + 3)? != "?" {
                return None;
            }
            let text_at = q1 + 3;
            let end = body[text_at..].find("?=")? + text_at;
            let text = &body[text_at..end];
            let bytes = match enc {
                "B" | "b" => base64(text.as_bytes()),
                "Q" | "q" => quoted_printable(text.replace('_', " ").as_bytes()),
                _ => return None,
            };
            Some((decode_charset(&bytes, charset), at + 2 + end + 2))
        })();
        match decoded {
            Some((text, consumed)) => {
                if !(last_was_word && before.trim().is_empty()) {
                    out.push_str(before);
                }
                out.push_str(&text);
                rest = &rest[consumed..];
                last_was_word = true;
            }
            None => {
                out.push_str(&rest[..at + 2]);
                rest = &rest[at + 2..];
                last_was_word = false;
            }
        }
    }
    out.push_str(rest);
    out
}

pub(crate) fn base64(b: &[u8]) -> Vec<u8> {
    let val = |c: u8| -> Option<u32> {
        Some(match c {
            b'A'..=b'Z' => c - b'A',
            b'a'..=b'z' => c - b'a' + 26,
            b'0'..=b'9' => c - b'0' + 52,
            b'+' | b'-' => 62,
            b'/' | b'_' => 63,
            _ => return None,
        } as u32)
    };
    let mut out = Vec::with_capacity(b.len() * 3 / 4);
    let mut acc = 0u32;
    let mut bits = 0;
    for &c in b {
        if c == b'=' {
            break;
        }
        let Some(v) = val(c) else {
            continue;
        };
        acc = (acc << 6) | v;
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            out.push((acc >> bits) as u8);
            acc &= (1 << bits) - 1;
        }
    }
    out
}

pub(crate) fn quoted_printable(b: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(b.len());
    let mut i = 0;
    while i < b.len() {
        if b[i] == b'=' {
            // A soft line break.
            if b.get(i + 1) == Some(&b'\r') && b.get(i + 2) == Some(&b'\n') {
                i += 3;
                continue;
            }
            if b.get(i + 1) == Some(&b'\n') {
                i += 2;
                continue;
            }
            if let (Some(&x), Some(&y)) = (b.get(i + 1), b.get(i + 2)) {
                if let Some(v) = hex(x, y) {
                    out.push(v);
                    i += 3;
                    continue;
                }
            }
        }
        out.push(b[i]);
        i += 1;
    }
    out
}

/// The parts of a multipart body, between `--boundary` lines up to `--boundary--`.
fn multipart<'a>(body: &'a [u8], boundary: &str) -> Vec<&'a [u8]> {
    let delim = format!("--{boundary}");
    let mut parts = Vec::new();
    let mut start: Option<usize> = None;
    let mut pos = 0;
    while pos <= body.len() {
        let end = body[pos..]
            .iter()
            .position(|&c| c == b'\n')
            .map_or(body.len(), |e| pos + e);
        let line = &body[pos..end];
        let line = line.strip_suffix(b"\r").unwrap_or(line);
        let trimmed = trim_end(line);
        if trimmed.starts_with(delim.as_bytes()) {
            let tail = &trimmed[delim.len()..];
            if tail.is_empty() || tail == b"--" {
                if let Some(s) = start {
                    // The line break before the delimiter belongs to it.
                    let mut e = pos;
                    if e > s && body[e - 1] == b'\n' {
                        e -= 1;
                        if e > s && body[e - 1] == b'\r' {
                            e -= 1;
                        }
                    }
                    parts.push(&body[s..e]);
                }
                if tail == b"--" {
                    return parts;
                }
                start = Some((end + 1).min(body.len()));
            }
        }
        pos = end + 1;
    }
    // No closing delimiter: the last part runs to the end.
    if let Some(s) = start {
        parts.push(&body[s..]);
    }
    parts
}

fn trim_end(b: &[u8]) -> &[u8] {
    let mut e = b.len();
    while e > 0 && (b[e - 1] == b' ' || b[e - 1] == b'\t') {
        e -= 1;
    }
    &b[..e]
}

fn part(b: &[u8], depth: usize, top: bool, out: &mut String, attachments: &mut Vec<String>) {
    if depth > MAX_DEPTH || out.len() > MAX_TEXT {
        return;
    }
    let (head, body) = split_head(b);
    let hs = headers(head);
    if top {
        for (label, name) in [
            ("Subject", "subject"),
            ("From", "from"),
            ("To", "to"),
            ("Cc", "cc"),
            ("Date", "date"),
        ] {
            if let Some(v) = header(&hs, name) {
                let v = decode_words(v);
                if !v.trim().is_empty() {
                    out.push_str(label);
                    out.push_str(": ");
                    out.push_str(v.trim());
                    out.push('\n');
                }
            }
        }
        out.push('\n');
    }
    let (mime, ps) = params(header(&hs, "content-type").unwrap_or("text/plain"));
    let mime = if mime.is_empty() {
        "text/plain".to_string()
    } else {
        mime
    };
    let (disposition, dps) = params(header(&hs, "content-disposition").unwrap_or(""));
    let filename = param(&dps, "filename")
        .or_else(|| param(&ps, "name"))
        .map(str::to_owned);
    if mime.starts_with("multipart/") {
        let Some(boundary) = param(&ps, "boundary") else {
            return;
        };
        let parts = multipart(body, boundary);
        if mime == "multipart/alternative" {
            // One of the alternatives: plain text when there is one, else the last (the richest).
            let pick = parts
                .iter()
                .find(|p| {
                    let (h, _) = split_head(p);
                    let hs = headers(h);
                    let (m, _) = params(header(&hs, "content-type").unwrap_or("text/plain"));
                    m.is_empty() || m == "text/plain"
                })
                .or(parts.last());
            if let Some(p) = pick {
                part(p, depth + 1, false, out, attachments);
            }
        } else {
            for p in parts {
                part(p, depth + 1, false, out, attachments);
            }
        }
        return;
    }
    let decoded = match header(&hs, "content-transfer-encoding")
        .map(|v| v.trim().to_ascii_lowercase())
        .as_deref()
    {
        Some("base64") => base64(body),
        Some("quoted-printable") => quoted_printable(body),
        _ => body.to_vec(),
    };
    if mime == "message/rfc822" || mime == "message/global" {
        out.push('\n');
        part(&decoded, depth + 1, true, out, attachments);
        return;
    }
    let attached = disposition == "attachment";
    let text = mime == "text/plain" || mime == "text/html" || mime == "text/enriched";
    if attached || !text {
        if let Some(f) = filename.filter(|f| !f.trim().is_empty()) {
            attachments.push(f.trim().to_owned());
        }
        return;
    }
    let body_text = match param(&ps, "charset") {
        Some(cs) => decode_charset(&decoded, cs),
        None => guess(&decoded),
    };
    if mime == "text/html" {
        out.push_str(&html_to_text(&body_text));
    } else {
        out.push_str(&body_text);
    }
    out.push('\n');
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    pub const SAMPLE: &str = "From: =?UTF-8?B?w4lsb2RpZSBNYXJ0aW4=?= <elodie@example.org>\r\n\
To: \"Bob\" <bob@example.org>,\r\n\tCarol <carol@example.org>\r\n\
Subject: =?ISO-8859-1?Q?R=E9union_du?= =?ISO-8859-1?Q?_lundi?=\r\n\
Date: Mon, 14 Jun 2021 10:22:01 +0200\r\n\
MIME-Version: 1.0\r\n\
Content-Type: multipart/mixed; boundary=\"outer\"\r\n\
\r\n\
This is a multi-part message in MIME format.\r\n\
--outer\r\n\
Content-Type: multipart/alternative; boundary=inner\r\n\
\r\n\
--inner\r\n\
Content-Type: text/plain; charset=iso-8859-1\r\n\
Content-Transfer-Encoding: quoted-printable\r\n\
\r\n\
Ordre du jour : le caf=E9 et la mar=\r\n\
mite.\r\n\
--inner\r\n\
Content-Type: text/html; charset=utf-8\r\n\
Content-Transfer-Encoding: base64\r\n\
\r\n\
PGh0bWw+PGJvZHk+SFRNTCBjb3B5IG9ubHk8L2JvZHk+PC9odG1sPg==\r\n\
--inner--\r\n\
--outer\r\n\
Content-Type: application/pdf; name=\"agenda.pdf\"\r\n\
Content-Disposition: attachment; filename*=UTF-8''r%C3%A9sum%C3%A9.pdf\r\n\
Content-Transfer-Encoding: base64\r\n\
\r\n\
JVBERi0xLjQK\r\n\
--outer\r\n\
Content-Type: message/rfc822\r\n\
\r\n\
Subject: Forwarded pelican\r\n\
From: zed@example.org\r\n\
\r\n\
The forwarded body.\r\n\
--outer--\r\n";

    #[test]
    fn mime_message() {
        let t = eml_text(SAMPLE.as_bytes());
        assert!(t.contains("Subject: Réunion du lundi\n"), "{t}");
        assert!(
            t.contains("From: Élodie Martin <elodie@example.org>"),
            "{t}"
        );
        assert!(t.contains("carol@example.org"), "{t}");
        assert!(t.contains("le café et la marmite."), "{t}");
        assert!(!t.contains("HTML copy only"), "one alternative only: {t}");
        assert!(t.contains("Attachments: résumé.pdf"), "{t}");
        assert!(
            !t.contains("JVBER"),
            "attachment contents are not read: {t}"
        );
        assert!(
            t.contains("Subject: Forwarded pelican") && t.contains("The forwarded body."),
            "{t}"
        );
        assert!(
            !t.contains("multi-part message"),
            "the preamble is not text: {t}"
        );
    }

    #[test]
    fn html_only_and_plain_messages() {
        let t = eml_text(
            b"Subject: Hi\nContent-Type: text/html; charset=windows-1252\n\n<p>Caf\xe9 &amp; <b>cr\xe8me</b></p>",
        );
        assert_eq!(
            t.split_whitespace().collect::<Vec<_>>(),
            ["Subject:", "Hi", "Café", "&", "crème"]
        );
        let t = eml_text(b"Subject: plain\n\nJust text.");
        assert!(t.contains("Just text."));
        assert_eq!(base64(b"SGVsbG8gd29ybGQ="), b"Hello world");
        assert_eq!(
            decode_words("=?utf-8?q?caf=C3=A9?= au lait"),
            "café au lait"
        );
        assert_eq!(decode_words("=?broken"), "=?broken");
    }

    #[test]
    fn damaged_messages_never_panic() {
        let s = SAMPLE.as_bytes();
        for cut in (0..s.len()).step_by(7) {
            let _ = eml_text(&s[..cut]);
        }
    }
}
