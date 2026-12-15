#![forbid(unsafe_code)]

use std::borrow::Cow;

fn is_whisper_noise_tag(tag_body: &str) -> bool {
    let t = tag_body.trim();
    t.eq_ignore_ascii_case("BLANK_AUDIO")
        || t.eq_ignore_ascii_case("MUSIC")
        || t.eq_ignore_ascii_case("APPLAUSE")
        || t.eq_ignore_ascii_case("LAUGHTER")
        || t.eq_ignore_ascii_case("SILENCE")
        || t.eq_ignore_ascii_case("INAUDIBLE")
        || t.eq_ignore_ascii_case("NOISE")
        || t.contains("-->")
}

fn strip_whisper_tags<'a>(input: &'a str, scratch: &mut String) -> Cow<'a, str> {
    if !input.as_bytes().iter().any(|&b| b == b'[' || b == b'(') {
        return Cow::Borrowed(input);
    }
    scratch.clear();
    let bytes = input.as_bytes();
    let len = bytes.len();
    let mut i = 0usize;
    let mut copy_from = 0usize;

    while i < len {
        let b = bytes[i];
        if b == b'[' || b == b'(' {
            let close = if b == b'[' { b']' } else { b')' };
            if let Some(rel_end) = bytes[i + 1..].iter().position(|&c| c == close) {
                let tag_body = &input[i + 1..i + 1 + rel_end];
                if is_whisper_noise_tag(tag_body) {
                    scratch.push_str(&input[copy_from..i]);
                    scratch.push(' ');
                    i = i + 1 + rel_end + 1;
                    copy_from = i;
                    continue;
                }
            }
        }
        i += 1;
    }
    if copy_from == 0 {
        return Cow::Borrowed(input);
    }
    scratch.push_str(&input[copy_from..]);
    Cow::Owned(scratch.clone())
}

#[derive(Debug, Clone, Copy)]
enum Command {
    Punct(&'static str),
    NewLine,
    NewParagraph,
    ScratchLast,
}

#[inline]
fn match_voice_command(words: &[&str], idx: usize) -> Option<(usize, Command)> {
    let w0 = words[idx];
    if idx + 2 < words.len()
        && w0.eq_ignore_ascii_case("delete")
        && words[idx + 1].eq_ignore_ascii_case("last")
        && words[idx + 2].eq_ignore_ascii_case("sentence")
    {
        return Some((3, Command::ScratchLast));
    }
    if idx + 1 < words.len() {
        let w1 = words[idx + 1];
        if w0.eq_ignore_ascii_case("new") {
            if w1.eq_ignore_ascii_case("paragraph") {
                return Some((2, Command::NewParagraph));
            }
            if w1.eq_ignore_ascii_case("line") {
                return Some((2, Command::NewLine));
            }
        } else if w0.eq_ignore_ascii_case("full") && w1.eq_ignore_ascii_case("stop") {
            return Some((2, Command::Punct(".")));
        } else if w0.eq_ignore_ascii_case("question") && w1.eq_ignore_ascii_case("mark") {
            return Some((2, Command::Punct("?")));
        } else if w0.eq_ignore_ascii_case("exclamation")
            && (w1.eq_ignore_ascii_case("mark") || w1.eq_ignore_ascii_case("point"))
        {
            return Some((2, Command::Punct("!")));
        } else if w0.eq_ignore_ascii_case("scratch") && w1.eq_ignore_ascii_case("that") {
            return Some((2, Command::ScratchLast));
        }
    }
    if w0.eq_ignore_ascii_case("period") {
        return Some((1, Command::Punct(".")));
    }
    if w0.eq_ignore_ascii_case("comma") {
        return Some((1, Command::Punct(",")));
    }
    if w0.eq_ignore_ascii_case("colon") {
        return Some((1, Command::Punct(":")));
    }
    if w0.eq_ignore_ascii_case("semicolon") {
        return Some((1, Command::Punct(";")));
    }
    None
}

#[inline]
fn remove_last_sentence(out: &mut String, base_offset: usize) {
    while out.len() > base_offset && matches!(out.as_bytes()[out.len() - 1], b' ' | b'\t') {
        out.pop();
    }
    if out.len() <= base_offset {
        return;
    }
    let bytes = out.as_bytes();
    let mut search_end = bytes.len();
    if matches!(bytes[search_end - 1], b'.' | b'!' | b'?') {
        search_end -= 1;
    }
    let mut cut = base_offset;
    for pos in (base_offset..search_end).rev() {
        if matches!(bytes[pos], b'.' | b'!' | b'?' | b'\n') {
            cut = pos + 1;
            break;
        }
    }
    out.truncate(cut);
    while out.len() > base_offset && out.as_bytes()[out.len() - 1] == b' ' {
        out.pop();
    }
}

fn normalize_into<'a>(
    input: &'a str,
    tag_scratch: &mut String,
    words: &mut Vec<&'a str>,
    out: &mut String,
) {
    let _ = words; // kept separate below because tag_scratch may own stripped string
    if input.trim().is_empty() {
        return;
    }
    let cleaned = strip_whisper_tags(input, tag_scratch);
    let raw_words: Vec<&str> = cleaned.split_whitespace().collect();
    if raw_words.is_empty() {
        return;
    }

    let base_offset = out.len();
    let mut cap_next = true;
    let mut i = 0usize;

    while i < raw_words.len() {
        if let Some((consumed, cmd)) = match_voice_command(&raw_words, i) {
            i += consumed;
            match cmd {
                Command::ScratchLast => {
                    remove_last_sentence(out, base_offset);
                    cap_next = out.len() == base_offset
                        || matches!(
                            out.as_bytes()[out.len() - 1],
                            b'\n' | b'.' | b'!' | b'?'
                        );
                }
                Command::NewLine => {
                    while out.len() > base_offset && out.as_bytes()[out.len() - 1] == b' ' {
                        out.pop();
                    }
                    if out.len() > base_offset {
                        out.push('\n');
                    }
                    cap_next = true;
                }
                Command::NewParagraph => {
                    while out.len() > base_offset && out.as_bytes()[out.len() - 1] == b' ' {
                        out.pop();
                    }
                    if out.len() > base_offset {
                        let bytes = out.as_bytes();
                        if bytes[bytes.len() - 1] == b'\n' {
                            if bytes.len() < base_offset + 2 || bytes[bytes.len() - 2] != b'\n' {
                                out.push('\n');
                            }
                        } else {
                            out.push_str("\n\n");
                        }
                    }
                    cap_next = true;
                }
                Command::Punct(p) => {
                    while out.len() > base_offset && out.as_bytes()[out.len() - 1] == b' ' {
                        out.pop();
                    }
                    out.push_str(p);
                    if matches!(p, "." | "!" | "?") {
                        cap_next = true;
                    }
                }
            }
        } else {
            let w = raw_words[i];
            i += 1;
            if out.len() > base_offset {
                let last = out.as_bytes()[out.len() - 1];
                if last != b'\n' && last != b' ' {
                    if w.len() == 1
                        && matches!(w.as_bytes()[0], b'.' | b',' | b'!' | b'?' | b':' | b';')
                    {
                        out.push_str(w);
                        if matches!(w.as_bytes()[0], b'.' | b'!' | b'?') {
                            cap_next = true;
                        }
                        continue;
                    }
                    out.push(' ');
                }
            }

            match w {
                "i" => {
                    out.push('I');
                    cap_next = false;
                }
                "i'm" => {
                    out.push_str("I'm");
                    cap_next = false;
                }
                "i've" => {
                    out.push_str("I've");
                    cap_next = false;
                }
                "i'll" => {
                    out.push_str("I'll");
                    cap_next = false;
                }
                "i'd" => {
                    out.push_str("I'd");
                    cap_next = false;
                }
                _ => {
                    if cap_next {
                        let mut chars = w.chars();
                        if let Some(first) = chars.next() {
                            out.push(first.to_ascii_uppercase());
                            out.push_str(chars.as_str());
                        }
                    } else {
                        out.push_str(w);
                    }
                    cap_next = w.as_bytes().last().is_some_and(|&b| matches!(b, b'.' | b'!' | b'?'));
                }
            }
        }
    }

    // Trim trailing whitespace in the newly appended region
    while out.len() > base_offset && out.as_bytes()[out.len() - 1].is_ascii_whitespace() {
        out.pop();
    }
}

pub fn normalize_transcript(input: &str) -> String {
    let mut tag_scratch = String::new();
    let mut words = Vec::new();
    let mut out = String::with_capacity(input.len() + 8);
    normalize_into(input, &mut tag_scratch, &mut words, &mut out);
    out
}

pub fn normalize_transcript_batch(batch_nul_separated: &str) -> String {
    if batch_nul_separated.is_empty() {
        return String::new();
    }
    let mut tag_scratch = String::with_capacity(256);
    let mut words = Vec::new();
    let mut out = String::with_capacity(batch_nul_separated.len());
    for (idx, item) in batch_nul_separated.split('\0').enumerate() {
        if idx > 0 {
            out.push('\0');
        }
        normalize_into(item, &mut tag_scratch, &mut words, &mut out);
    }
    out
}
