//! Plan D11: search by meaning, on this PC.
//!
//! An optional sentence-embedding model turns the start of each indexed document (its name and first pieces of
//! text) into vectors of 384 numbers; a query is turned into one the same way, and the documents whose vectors point
//! the closest way (cosine) are listed, so "rental contract" finds a file that says "tenancy agreement".
//!
//! The model is all-MiniLM-L6-v2 (sentence-transformers, Apache-2.0): a 6-layer BERT encoder, 22.7 M weights,
//! 87 MB as `model.safetensors` plus its `vocab.txt`. The engine never downloads it: the app does, when the user
//! asks, checks it against pinned SHA-256 hashes and passes its folder here.
//!
//! Inference is plain Rust, with no runtime and no crate the DLL did not have: a BERT encoder is a few matrix products, layer norms,
//! a softmax and GELU. The matrix product works on eight tokens at a time so each weight is read once per eight,
//! in loops the compiler turns into SIMD (AVX2 when the CPU has it, NEON on ARM64). This keeps the DLL small (an ONNX runtime would add about 11 MB per architecture) and builds the same on x64 and ARM64.
//!
//! Vectors are kept apart from the content index, in a side file (`content-index.vec`), one byte per number with a
//! scale per vector, so turning the feature on or off never touches the word index.

use crate::search::content::ContentIndex;
use crate::search::extract::Kind;
use std::collections::HashMap;
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::Instant;
use unicode_normalization::UnicodeNormalization;
use unicode_properties::general_category::{
    GeneralCategory, GeneralCategoryGroup, UnicodeGeneralCategory,
};

/// Numbers per vector.
pub const DIM: usize = 384;
/// The model the vectors were made with; vectors of another model are made again.
pub const MODEL_ID: &str = "sentence-transformers/all-MiniLM-L6-v2@e4ce9877";
pub const MODEL_FILE: &str = "model.safetensors";
pub const VOCAB_FILE: &str = "vocab.txt";

const HEADS: usize = 12;
const LAYER_NORM_EPS: f32 = 1e-12;
/// Word pieces in one piece of a document or in a query (plus the two markers, 128 in all).
const PIECE_TOKENS: usize = 126;
/// Words put in one piece of a document before it is cut into word pieces (about 126 word pieces).
const PIECE_WORDS: usize = 90;
/// Pieces of a document that get a vector: its name with the start of its text, then the next ones.
pub const MAX_PIECES: usize = 3;
/// Characters of a document's text looked at.
const TEXT_CHARS: usize = 8000;
/// Characters kept from the start of each piece to show under a result.
const SNIPPET_CHARS: usize = 200;
/// Files embedded between progress checks and checkpoints.
const BATCH: usize = 32;

const MAGIC: &[u8; 8] = b"WFSVEC01";
const FOOTER: &[u8; 8] = b"WFSVEND1";
const VERSION: u32 = 1;

// ---------------------------------------------------------------- tokenizer

/// BERT's WordPiece tokenizer for an uncased vocabulary: text is cleaned, lower-cased, stripped of accents and
/// split at spaces and punctuation; each word is then cut into the longest pieces the vocabulary has.
pub struct WordPiece {
    vocab: HashMap<String, u32>,
    unk: u32,
    pub cls: u32,
    pub sep: u32,
}

impl WordPiece {
    /// Reads a `vocab.txt` (one piece per line; a piece's id is its line number).
    pub fn from_text(text: &str) -> Result<WordPiece, String> {
        let vocab: HashMap<String, u32> = text
            .lines()
            .enumerate()
            .map(|(i, l)| (l.trim_end_matches('\r').to_owned(), i as u32))
            .collect();
        let id = |t: &str| {
            vocab
                .get(t)
                .copied()
                .ok_or_else(|| format!("the model's vocabulary has no {t}"))
        };
        Ok(WordPiece {
            unk: id("[UNK]")?,
            cls: id("[CLS]")?,
            sep: id("[SEP]")?,
            vocab,
        })
    }

    /// The word pieces of `text`, at most `max` (no markers).
    pub fn pieces(&self, text: &str, max: usize) -> Vec<u32> {
        let mut out = Vec::new();
        for word in basic_tokens(text) {
            if out.len() >= max {
                break;
            }
            self.word(&word, &mut out);
        }
        out.truncate(max);
        out
    }

    /// `[CLS]`, the word pieces of `text` (at most `max`), `[SEP]`.
    pub fn encode(&self, text: &str, max: usize) -> Vec<u32> {
        let mut ids = Vec::with_capacity(max + 2);
        ids.push(self.cls);
        ids.extend(self.pieces(text, max));
        ids.push(self.sep);
        ids
    }

    fn word(&self, word: &str, out: &mut Vec<u32>) {
        if word.chars().count() > 100 {
            out.push(self.unk);
            return;
        }
        let mut pieces = Vec::new();
        let mut buf = String::new();
        let mut start = 0;
        while start < word.len() {
            let mut end = word.len();
            let mut found = None;
            while start < end {
                buf.clear();
                if start > 0 {
                    buf.push_str("##");
                }
                buf.push_str(&word[start..end]);
                if let Some(&id) = self.vocab.get(buf.as_str()) {
                    found = Some(id);
                    break;
                }
                end = word[..end]
                    .char_indices()
                    .next_back()
                    .map_or(start, |(i, _)| i);
            }
            match found {
                Some(id) => {
                    pieces.push(id);
                    start = end;
                }
                None => {
                    out.push(self.unk);
                    return;
                }
            }
        }
        out.extend(pieces);
    }
}

fn is_whitespace(c: char) -> bool {
    matches!(c, ' ' | '\t' | '\n' | '\r') || c.general_category() == GeneralCategory::SpaceSeparator
}

fn is_control(c: char) -> bool {
    !matches!(c, '\t' | '\n' | '\r')
        && matches!(
            c.general_category(),
            GeneralCategory::Control | GeneralCategory::Format
        )
}

fn is_punctuation(c: char) -> bool {
    let n = c as u32;
    (33..=47).contains(&n)
        || (58..=64).contains(&n)
        || (91..=96).contains(&n)
        || (123..=126).contains(&n)
        || c.general_category_group() == GeneralCategoryGroup::Punctuation
}

fn is_cjk(c: char) -> bool {
    matches!(c as u32,
        0x4E00..=0x9FFF | 0x3400..=0x4DBF | 0x20000..=0x2A6DF | 0x2A700..=0x2B73F
        | 0x2B740..=0x2B81F | 0x2B820..=0x2CEAF | 0xF900..=0xFAFF | 0x2F800..=0x2FA1F)
}

/// BERT's basic tokenizer (uncased): words and punctuation marks, lower case, without accents.
fn basic_tokens(text: &str) -> Vec<String> {
    let mut tokens = Vec::new();
    let mut cur = String::new();
    fn flush(cur: &mut String, tokens: &mut Vec<String>) {
        if !cur.is_empty() {
            tokens.push(std::mem::take(cur));
        }
    }
    for c in text.chars() {
        if c == '\0' || c == '\u{fffd}' || is_control(c) {
            continue;
        }
        if is_whitespace(c) {
            flush(&mut cur, &mut tokens);
            continue;
        }
        if is_cjk(c) {
            flush(&mut cur, &mut tokens);
            tokens.push(c.to_string());
            continue;
        }
        for d in c.to_lowercase().nfd() {
            if d.general_category() == GeneralCategory::NonspacingMark {
                continue;
            }
            if is_punctuation(d) {
                flush(&mut cur, &mut tokens);
                tokens.push(d.to_string());
            } else {
                cur.push(d);
            }
        }
    }
    flush(&mut cur, &mut tokens);
    tokens
}

// ---------------------------------------------------------------- the encoder

struct Linear {
    /// `inp` rows of `out` weights: PyTorch's `out x inp` layout transposed, so a product reads rows.
    wt: Vec<f32>,
    b: Vec<f32>,
    inp: usize,
    out: usize,
}

impl Linear {
    /// From weights in PyTorch's layout (`out` rows of `inp`).
    fn new(w: &[f32], b: Vec<f32>, inp: usize, out: usize) -> Linear {
        let mut wt = vec![0f32; inp * out];
        for o in 0..out {
            for k in 0..inp {
                wt[k * out + o] = w[o * inp + k];
            }
        }
        Linear { wt, b, inp, out }
    }
}

struct Norm {
    g: Vec<f32>,
    b: Vec<f32>,
}

struct Layer {
    q: Linear,
    k: Linear,
    v: Linear,
    o: Linear,
    ln1: Norm,
    up: Linear,
    down: Linear,
    ln2: Norm,
}

/// all-MiniLM-L6-v2 (or any BERT encoder of the same shape): text in, a unit vector out (mean of the last layer).
pub struct MiniLm {
    tok: WordPiece,
    word: Vec<f32>,
    pos: Vec<f32>,
    typ: Vec<f32>,
    ln: Norm,
    layers: Vec<Layer>,
    hidden: usize,
    max_pos: usize,
}

/// The tensors of a `.safetensors` file: name -> (shape, offset of its data, length of its data).
struct SafeTensors {
    file: std::fs::File,
    base: u64,
    entries: HashMap<String, (Vec<usize>, String, u64, u64)>,
}

impl SafeTensors {
    fn open(path: &Path) -> Result<SafeTensors, String> {
        let mut file = std::fs::File::open(path).map_err(|e| format!("{}: {e}", path.display()))?;
        let total = file.metadata().map_err(|e| e.to_string())?.len();
        let mut len = [0u8; 8];
        file.read_exact(&mut len)
            .map_err(|_| "the model file is damaged (too short)".to_string())?;
        let n = u64::from_le_bytes(len);
        if n == 0 || n > 16 << 20 || 8 + n > total {
            return Err("the model file is damaged (bad header)".into());
        }
        let mut header = vec![0u8; n as usize];
        file.read_exact(&mut header)
            .map_err(|_| "the model file is damaged (short header)".to_string())?;
        let json: serde_json::Value = serde_json::from_slice(&header)
            .map_err(|_| "the model file is damaged (header is not JSON)".to_string())?;
        let mut entries = HashMap::new();
        let base = 8 + n;
        for (name, v) in json.as_object().into_iter().flatten() {
            if name == "__metadata__" {
                continue;
            }
            let shape: Vec<usize> = v["shape"]
                .as_array()
                .map(|a| {
                    a.iter()
                        .filter_map(|x| x.as_u64())
                        .map(|x| x as usize)
                        .collect()
                })
                .unwrap_or_default();
            let dtype = v["dtype"].as_str().unwrap_or_default().to_owned();
            let offs: Vec<u64> = v["data_offsets"]
                .as_array()
                .map(|a| a.iter().filter_map(|x| x.as_u64()).collect())
                .unwrap_or_default();
            if offs.len() != 2 || offs[1] < offs[0] || base + offs[1] > total {
                return Err(format!("the model file is damaged ({name})"));
            }
            entries.insert(name.clone(), (shape, dtype, offs[0], offs[1] - offs[0]));
        }
        Ok(SafeTensors {
            file,
            base,
            entries,
        })
    }

    /// The numbers of tensor `name`, which must have `shape`.
    fn get(&mut self, name: &str, shape: &[usize]) -> Result<Vec<f32>, String> {
        let (have, dtype, at, len) = self
            .entries
            .get(name)
            .cloned()
            .ok_or_else(|| format!("the model has no {name}"))?;
        if have != shape {
            return Err(format!("{name} has shape {have:?}, not {shape:?}"));
        }
        let count: usize = shape.iter().product();
        let (width, f16) = match dtype.as_str() {
            "F32" => (4, false),
            "F16" => (2, true),
            other => return Err(format!("{name} is {other}; only F32 and F16 are read")),
        };
        if len != (count * width) as u64 {
            return Err(format!("the model file is damaged ({name})"));
        }
        let mut bytes = vec![0u8; len as usize];
        self.file
            .seek(SeekFrom::Start(self.base + at))
            .and_then(|_| self.file.read_exact(&mut bytes))
            .map_err(|e| format!("the model file could not be read: {e}"))?;
        Ok(if f16 {
            bytes
                .as_chunks::<2>()
                .0
                .iter()
                .map(|b| f16_to_f32(u16::from_le_bytes(*b)))
                .collect()
        } else {
            bytes
                .as_chunks::<4>()
                .0
                .iter()
                .map(|b| f32::from_le_bytes(*b))
                .collect()
        })
    }

    fn shape(&self, name: &str) -> Option<Vec<usize>> {
        self.entries.get(name).map(|e| e.0.clone())
    }
}

fn f16_to_f32(h: u16) -> f32 {
    let sign = ((h >> 15) as u32) << 31;
    let exp = ((h >> 10) & 0x1f) as u32;
    let frac = (h & 0x3ff) as u32;
    let bits = match (exp, frac) {
        (0, 0) => sign,
        (0, f) => {
            // subnormal: normalise
            let mut e = 127 - 15 + 1;
            let mut f = f;
            while f & 0x400 == 0 {
                f <<= 1;
                e -= 1;
            }
            sign | (e << 23) | ((f & 0x3ff) << 13)
        }
        (0x1f, f) => sign | 0x7f80_0000 | (f << 13),
        (e, f) => sign | ((e + 127 - 15) << 23) | (f << 13),
    };
    f32::from_bits(bits)
}

impl MiniLm {
    /// Loads the model in `dir` (`model.safetensors` and `vocab.txt`).
    pub fn load(dir: &Path) -> Result<MiniLm, String> {
        let vocab = std::fs::read_to_string(dir.join(VOCAB_FILE))
            .map_err(|e| format!("{}: {e}", dir.join(VOCAB_FILE).display()))?;
        let tok = WordPiece::from_text(&vocab)?;
        let mut st = SafeTensors::open(&dir.join(MODEL_FILE))?;
        let ws = st
            .shape("embeddings.word_embeddings.weight")
            .ok_or("the model has no word embeddings")?;
        if ws.len() != 2 || ws[1] != DIM {
            return Err(format!("the model makes vectors of {ws:?}, not {DIM}"));
        }
        let (vocab_n, h) = (ws[0], ws[1]);
        let max_pos = st
            .shape("embeddings.position_embeddings.weight")
            .and_then(|s| s.first().copied())
            .ok_or("the model has no position embeddings")?;
        let word = st.get("embeddings.word_embeddings.weight", &[vocab_n, h])?;
        let pos = st.get("embeddings.position_embeddings.weight", &[max_pos, h])?;
        let typ = st.get("embeddings.token_type_embeddings.weight", &[2, h])?;
        let ln = Norm {
            g: st.get("embeddings.LayerNorm.weight", &[h])?,
            b: st.get("embeddings.LayerNorm.bias", &[h])?,
        };
        let mut layers = Vec::new();
        while st
            .shape(&format!(
                "encoder.layer.{}.attention.self.query.weight",
                layers.len()
            ))
            .is_some()
        {
            let p = format!("encoder.layer.{}.", layers.len());
            let inter = st
                .shape(&format!("{p}intermediate.dense.weight"))
                .and_then(|s| s.first().copied())
                .ok_or("the model's layers are incomplete")?;
            let mut lin = |name: &str, out: usize, inp: usize| -> Result<Linear, String> {
                let w = st.get(&format!("{p}{name}.weight"), &[out, inp])?;
                Ok(Linear::new(
                    &w,
                    st.get(&format!("{p}{name}.bias"), &[out])?,
                    inp,
                    out,
                ))
            };
            let q = lin("attention.self.query", h, h)?;
            let k = lin("attention.self.key", h, h)?;
            let v = lin("attention.self.value", h, h)?;
            let o = lin("attention.output.dense", h, h)?;
            let up = lin("intermediate.dense", inter, h)?;
            let down = lin("output.dense", h, inter)?;
            let ln1 = Norm {
                g: st.get(&format!("{p}attention.output.LayerNorm.weight"), &[h])?,
                b: st.get(&format!("{p}attention.output.LayerNorm.bias"), &[h])?,
            };
            let ln2 = Norm {
                g: st.get(&format!("{p}output.LayerNorm.weight"), &[h])?,
                b: st.get(&format!("{p}output.LayerNorm.bias"), &[h])?,
            };
            layers.push(Layer {
                q,
                k,
                v,
                o,
                ln1,
                up,
                down,
                ln2,
            });
        }
        if layers.is_empty() {
            return Err("the model has no layers".into());
        }
        Ok(MiniLm {
            tok,
            word,
            pos,
            typ,
            ln,
            layers,
            hidden: h,
            max_pos,
        })
    }

    pub fn tokenizer(&self) -> &WordPiece {
        &self.tok
    }

    /// The unit vector of a sequence of token ids (with its markers).
    pub fn embed_ids(&self, ids: &[u32]) -> Vec<f32> {
        let h = self.hidden;
        let n = ids.len().min(self.max_pos);
        let vocab_n = self.word.len() / h;
        let mut x = vec![0f32; n * h];
        for (t, &id) in ids.iter().take(n).enumerate() {
            let id = (id as usize).min(vocab_n - 1);
            let row = &mut x[t * h..(t + 1) * h];
            let (w, p) = (
                &self.word[id * h..(id + 1) * h],
                &self.pos[t * h..(t + 1) * h],
            );
            for j in 0..h {
                row[j] = w[j] + p[j] + self.typ[j];
            }
            layer_norm(row, &self.ln);
        }
        let hd = h / HEADS;
        let scale = 1.0 / (hd as f32).sqrt();
        let mut scores = vec![0f32; n];
        for layer in &self.layers {
            let q = layer.q.apply(&x, n);
            let k = layer.k.apply(&x, n);
            let v = layer.v.apply(&x, n);
            let mut ctx = vec![0f32; n * h];
            for head in 0..HEADS {
                let off = head * hd;
                for i in 0..n {
                    let qi = &q[i * h + off..i * h + off + hd];
                    for (j, s) in scores.iter_mut().enumerate() {
                        *s = dot(qi, &k[j * h + off..j * h + off + hd]) * scale;
                    }
                    softmax(&mut scores);
                    let out = &mut ctx[i * h + off..i * h + off + hd];
                    for (j, &s) in scores.iter().enumerate() {
                        let vj = &v[j * h + off..j * h + off + hd];
                        for (o, &vv) in out.iter_mut().zip(vj) {
                            *o += s * vv;
                        }
                    }
                }
            }
            let a = layer.o.apply(&ctx, n);
            for (xi, ai) in x.iter_mut().zip(&a) {
                *xi += ai;
            }
            for row in x.chunks_exact_mut(h) {
                layer_norm(row, &layer.ln1);
            }
            let mut u = layer.up.apply(&x, n);
            for e in u.iter_mut() {
                *e = gelu(*e);
            }
            let d = layer.down.apply(&u, n);
            for (xi, di) in x.iter_mut().zip(&d) {
                *xi += di;
            }
            for row in x.chunks_exact_mut(h) {
                layer_norm(row, &layer.ln2);
            }
        }
        let mut mean = vec![0f32; h];
        for row in x.chunks_exact(h) {
            for (m, r) in mean.iter_mut().zip(row) {
                *m += r;
            }
        }
        normalize(&mut mean);
        mean
    }

    /// The unit vector of `text` (its first 126 word pieces).
    pub fn embed_text(&self, text: &str) -> Vec<f32> {
        self.embed_ids(&self.tok.encode(text, PIECE_TOKENS))
    }
}

impl Linear {
    fn apply(&self, x: &[f32], rows: usize) -> Vec<f32> {
        let mut out = vec![0f32; rows * self.out];
        #[cfg(target_arch = "x86_64")]
        {
            if std::arch::is_x86_feature_detected!("avx2") {
                // SAFETY: the CPU has AVX2 (checked just above).
                unsafe { matmul_avx2(x, rows, self, &mut out) };
                return out;
            }
        }
        matmul(x, rows, self, &mut out);
        out
    }
}

#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn matmul_avx2(x: &[f32], rows: usize, l: &Linear, out: &mut [f32]) {
    matmul(x, rows, l, out)
}

/// `out = x · Wᵀ + b`. Eight rows of `x` at a time: for each input number, its weight row (contiguous in the
/// transposed layout) is added to the eight output rows, so each weight is read once per eight tokens and the inner
/// loop has no sum to reduce, which the compiler turns into plain SIMD.
#[inline(always)]
fn matmul(x: &[f32], rows: usize, l: &Linear, out: &mut [f32]) {
    let (inp, outd) = (l.inp, l.out);
    for (r0, block) in (0..rows).step_by(8).zip(out.chunks_mut(8 * outd)) {
        let n = block.len() / outd;
        for row in block.chunks_exact_mut(outd) {
            row.copy_from_slice(&l.b);
        }
        for (k, wk) in l.wt.chunks_exact(outd).enumerate().take(inp) {
            for (t, row) in block.chunks_exact_mut(outd).enumerate().take(n) {
                let a = x[(r0 + t) * inp + k];
                if a == 0.0 {
                    continue;
                }
                for (o, &w) in row.iter_mut().zip(wk) {
                    *o += a * w;
                }
            }
        }
    }
}

#[inline(always)]
fn dot(a: &[f32], b: &[f32]) -> f32 {
    let n = a.len().min(b.len());
    let (a8, ar) = a[..n].as_chunks::<8>();
    let (b8, br) = b[..n].as_chunks::<8>();
    let mut acc = [0f32; 8];
    for (x, y) in a8.iter().zip(b8) {
        for i in 0..8 {
            acc[i] += x[i] * y[i];
        }
    }
    let mut s: f32 = acc.iter().sum();
    for (x, y) in ar.iter().zip(br) {
        s += x * y;
    }
    s
}

fn layer_norm(row: &mut [f32], n: &Norm) {
    let len = row.len() as f32;
    let mean = row.iter().sum::<f32>() / len;
    let var = row.iter().map(|v| (v - mean) * (v - mean)).sum::<f32>() / len;
    let inv = 1.0 / (var + LAYER_NORM_EPS).sqrt();
    for ((v, g), b) in row.iter_mut().zip(&n.g).zip(&n.b) {
        *v = (*v - mean) * inv * g + b;
    }
}

fn softmax(v: &mut [f32]) {
    let max = v.iter().copied().fold(f32::NEG_INFINITY, f32::max);
    let mut sum = 0.0;
    for e in v.iter_mut() {
        *e = (*e - max).exp();
        sum += *e;
    }
    for e in v.iter_mut() {
        *e /= sum;
    }
}

/// GELU as BERT uses it (with the error function, not the tanh estimate).
fn gelu(x: f32) -> f32 {
    0.5 * x * (1.0 + erf(x / std::f32::consts::SQRT_2))
}

/// The error function (Abramowitz and Stegun 7.1.26, error under 1.5e-7).
fn erf(x: f32) -> f32 {
    let x = x as f64;
    let t = 1.0 / (1.0 + 0.327_591_1 * x.abs());
    let y = 1.0
        - (((((1.061_405_429 * t - 1.453_152_027) * t) + 1.421_413_741) * t - 0.284_496_736) * t
            + 0.254_829_592)
            * t
            * (-x * x).exp();
    (if x < 0.0 { -y } else { y }) as f32
}

fn normalize(v: &mut [f32]) {
    let n = v.iter().map(|x| x * x).sum::<f32>().sqrt();
    if n > 0.0 {
        for e in v.iter_mut() {
            *e /= n;
        }
    }
}

// ---------------------------------------------------------------- what is embedded

/// A model that turns text into unit vectors of [`DIM`] numbers.
pub trait Embedder: Sync {
    /// Names the model; vectors made by another model are made again.
    fn id(&self) -> &str;
    fn embed(&self, text: &str) -> Vec<f32>;
}

impl Embedder for MiniLm {
    fn id(&self) -> &str {
        MODEL_ID
    }

    fn embed(&self, text: &str) -> Vec<f32> {
        self.embed_text(text)
    }
}

/// A file's name as words: "tenancy_agreement-2024.pdf" -> "tenancy agreement 2024".
fn title_words(path: &str) -> String {
    let name = path.rsplit(['\\', '/']).next().unwrap_or(path);
    let stem = match name.rfind('.') {
        Some(i) if i > 0 => &name[..i],
        _ => name,
    };
    stem.chars()
        .map(|c| {
            if c == '_' || c == '-' || c == '.' {
                ' '
            } else {
                c
            }
        })
        .collect()
}

/// The pieces of a document that get a vector: (the text embedded, the text shown under a result). The first
/// piece starts with the file's name.
pub fn pieces_of(path: &str, text: &str) -> Vec<(String, String)> {
    let title = title_words(path);
    let cut = text
        .char_indices()
        .nth(TEXT_CHARS)
        .map_or(text, |(i, _)| &text[..i]);
    let words: Vec<&str> = cut.split_whitespace().collect();
    let mut out = Vec::new();
    for (n, group) in words.chunks(PIECE_WORDS).take(MAX_PIECES).enumerate() {
        let body = group.join(" ");
        let shown: String = body.chars().take(SNIPPET_CHARS).collect();
        let embedded = if n == 0 && !title.trim().is_empty() {
            format!("{}. {body}", title.trim())
        } else {
            body
        };
        out.push((embedded, shown));
    }
    if out.is_empty() {
        out.push((title.trim().to_owned(), String::new()));
    }
    out
}

// ---------------------------------------------------------------- the vector file

/// One vector, one byte per number: number = `q * scale`.
#[derive(Debug, Clone)]
pub struct Piece {
    pub scale: f32,
    pub q: Vec<i8>,
    /// The start of the piece, shown under a result.
    pub snippet: String,
}

impl Piece {
    pub fn of(v: &[f32], snippet: String) -> Piece {
        let max = v.iter().fold(0f32, |m, x| m.max(x.abs()));
        let scale = if max > 0.0 { max / 127.0 } else { 1.0 };
        Piece {
            scale,
            q: v.iter()
                .map(|x| (x / scale).round().clamp(-127.0, 127.0) as i8)
                .collect(),
            snippet,
        }
    }

    /// Cosine with the unit vector `query` (this vector is a unit vector too, up to rounding).
    pub fn score(&self, query: &[f32]) -> f32 {
        let mut s = 0f32;
        for (a, &b) in query.iter().zip(&self.q) {
            s += a * b as f32;
        }
        s * self.scale
    }
}

/// The vectors of one file.
#[derive(Debug, Clone)]
pub struct VecDoc {
    pub path: String,
    pub size: u64,
    pub modified_ns: i64,
    pub kind: u8,
    pub pieces: Vec<Piece>,
}

/// The vectors of the indexed files (`content-index.vec`).
#[derive(Debug, Clone, Default)]
pub struct VectorIndex {
    pub model: String,
    /// Unix seconds of the last update.
    pub built: i64,
    pub docs: Vec<VecDoc>,
}

/// Where the vectors of the content index `index_file` are kept: beside it, `.vec`.
pub fn vector_file(index_file: &Path) -> PathBuf {
    index_file.with_extension("vec")
}

fn put_str(out: &mut Vec<u8>, s: &str) {
    out.extend_from_slice(&(s.len() as u32).to_le_bytes());
    out.extend_from_slice(s.as_bytes());
}

struct Reader<'a> {
    data: &'a [u8],
    at: usize,
}

impl<'a> Reader<'a> {
    fn take(&mut self, n: usize) -> Result<&'a [u8], String> {
        let end = self.at.checked_add(n).filter(|&e| e <= self.data.len());
        let end = end.ok_or_else(|| DAMAGED.to_string())?;
        let s = &self.data[self.at..end];
        self.at = end;
        Ok(s)
    }
    fn u8(&mut self) -> Result<u8, String> {
        Ok(self.take(1)?[0])
    }
    fn u32(&mut self) -> Result<u32, String> {
        Ok(u32::from_le_bytes(
            self.take(4)?.try_into().map_err(|_| DAMAGED)?,
        ))
    }
    fn u64(&mut self) -> Result<u64, String> {
        Ok(u64::from_le_bytes(
            self.take(8)?.try_into().map_err(|_| DAMAGED)?,
        ))
    }
    fn f32(&mut self) -> Result<f32, String> {
        Ok(f32::from_bits(self.u32()?))
    }
    fn str(&mut self) -> Result<String, String> {
        let n = self.u32()? as usize;
        String::from_utf8(self.take(n)?.to_vec()).map_err(|_| DAMAGED.to_string())
    }
}

const DAMAGED: &str = "the search-by-meaning vectors file is damaged";

impl VectorIndex {
    pub fn pieces(&self) -> usize {
        self.docs.iter().map(|d| d.pieces.len()).sum()
    }

    fn to_bytes(&self) -> Vec<u8> {
        let mut out = Vec::with_capacity(64 + self.docs.len() * (DIM + 300));
        out.extend_from_slice(MAGIC);
        out.extend_from_slice(&VERSION.to_le_bytes());
        out.extend_from_slice(&(DIM as u32).to_le_bytes());
        put_str(&mut out, &self.model);
        out.extend_from_slice(&self.built.to_le_bytes());
        out.extend_from_slice(&(self.docs.len() as u32).to_le_bytes());
        for d in &self.docs {
            put_str(&mut out, &d.path);
            out.extend_from_slice(&d.size.to_le_bytes());
            out.extend_from_slice(&d.modified_ns.to_le_bytes());
            out.push(d.kind);
            out.push(d.pieces.len().min(255) as u8);
            for p in d.pieces.iter().take(255) {
                out.extend_from_slice(&p.scale.to_bits().to_le_bytes());
                out.extend(p.q.iter().map(|&b| b as u8));
                put_str(&mut out, &p.snippet);
            }
        }
        let sum = xxhash_rust::xxh3::xxh3_64(&out);
        out.extend_from_slice(&sum.to_le_bytes());
        out.extend_from_slice(FOOTER);
        out
    }

    fn from_bytes(all: &[u8]) -> Result<VectorIndex, String> {
        if all.len() < 8 + 16 || &all[..8] != MAGIC || &all[all.len() - 8..] != FOOTER {
            return Err(DAMAGED.into());
        }
        let body = &all[..all.len() - 16];
        let sum = u64::from_le_bytes(
            all[all.len() - 16..all.len() - 8]
                .try_into()
                .map_err(|_| DAMAGED)?,
        );
        if xxhash_rust::xxh3::xxh3_64(body) != sum {
            return Err(DAMAGED.into());
        }
        let mut r = Reader { data: body, at: 8 };
        if r.u32()? != VERSION {
            return Err("the search-by-meaning vectors were made by another version".into());
        }
        let dim = r.u32()? as usize;
        if dim != DIM {
            return Err(DAMAGED.into());
        }
        let model = r.str()?;
        let built = r.u64()? as i64;
        let n = r.u32()? as usize;
        let mut docs = Vec::with_capacity(n.min(1 << 20));
        for _ in 0..n {
            let path = r.str()?;
            let size = r.u64()?;
            let modified_ns = r.u64()? as i64;
            let kind = r.u8()?;
            let count = r.u8()? as usize;
            let mut pieces = Vec::with_capacity(count);
            for _ in 0..count {
                let scale = r.f32()?;
                let q = r.take(dim)?.iter().map(|&b| b as i8).collect();
                let snippet = r.str()?;
                pieces.push(Piece { scale, q, snippet });
            }
            docs.push(VecDoc {
                path,
                size,
                modified_ns,
                kind,
                pieces,
            });
        }
        if r.at != body.len() {
            return Err(DAMAGED.into());
        }
        Ok(VectorIndex { model, built, docs })
    }

    /// Saves to `file` through a temporary file, so a crash never leaves half a file.
    pub fn save(&self, file: &Path) -> Result<(), String> {
        if let Some(dir) = file.parent() {
            std::fs::create_dir_all(dir).map_err(|e| e.to_string())?;
        }
        let temp = file.with_extension("vec.tmp");
        let write = || -> std::io::Result<()> {
            let mut f = std::fs::File::create(&temp)?;
            f.write_all(&self.to_bytes())?;
            f.sync_all()?;
            drop(f);
            std::fs::rename(&temp, file)
        };
        write().map_err(|e| {
            let _ = std::fs::remove_file(&temp);
            format!("the search-by-meaning vectors could not be saved: {e}")
        })
    }

    pub fn load(file: &Path) -> Result<VectorIndex, String> {
        let all = std::fs::read(file).map_err(|e| e.to_string())?;
        VectorIndex::from_bytes(&all)
    }
}

// ---------------------------------------------------------------- update

/// Progress and stop of an update (the status strip's Pause cancels it; what was done is kept).
#[derive(Default)]
pub struct UpdateControl {
    pub cancel: AtomicBool,
    pub total: AtomicU64,
    pub done: AtomicU64,
}

#[derive(Debug, Default, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdateReport {
    /// Files with vectors after the update.
    pub files: u64,
    /// Files embedded now (new or changed).
    pub embedded: u64,
    /// Files whose vectors were kept (unchanged).
    pub reused: u64,
    /// Files no longer in the content index, dropped.
    pub removed: u64,
    /// Files left for the next update (the update was stopped).
    pub left: u64,
    pub cancelled: bool,
    pub seconds: f64,
}

fn key(path: &str) -> String {
    path.to_lowercase()
}

/// Brings `previous` up to date with `content`: unchanged files keep their vectors, new and changed files are read
/// (their stored text, or the file again, never an online-only file) and embedded on `threads` threads. Stopped
/// through `ctrl`, it returns what was done (the rest is embedded next time). `checkpoint` is called now and then
/// with the vectors so far, so a long first update that is interrupted keeps its work.
pub fn update(
    content: &ContentIndex,
    previous: Option<&VectorIndex>,
    emb: &dyn Embedder,
    ctrl: &UpdateControl,
    threads: usize,
    mut checkpoint: impl FnMut(&VectorIndex),
) -> (VectorIndex, UpdateReport) {
    let started = Instant::now();
    let mut old: HashMap<String, &VecDoc> = HashMap::new();
    if let Some(p) = previous.filter(|p| p.model == emb.id()) {
        for d in &p.docs {
            old.insert(key(&d.path), d);
        }
    }
    let mut report = UpdateReport::default();
    let mut out = VectorIndex {
        model: emb.id().to_owned(),
        built: chrono::Utc::now().timestamp(),
        docs: Vec::with_capacity(content.docs.len()),
    };
    let mut todo = Vec::new();
    for (i, doc) in content.docs.iter().enumerate() {
        match old.remove(&key(&doc.path)) {
            Some(v) if v.size == doc.size && v.modified_ns == doc.modified_ns => {
                let mut v = v.clone();
                v.path.clone_from(&doc.path);
                v.kind = doc.kind;
                out.docs.push(v);
                report.reused += 1;
            }
            _ => todo.push(i),
        }
    }
    report.removed = old.len() as u64;
    ctrl.total.store(todo.len() as u64, Ordering::Relaxed);
    ctrl.done.store(0, Ordering::Relaxed);
    let pool = rayon::ThreadPoolBuilder::new()
        .num_threads(threads.max(1))
        .thread_name(|i| format!("meaning-{i}"))
        .build()
        .ok();
    let embed_doc = |i: usize| -> VecDoc {
        let doc = &content.docs[i];
        let text = content.text_of(i).unwrap_or_default();
        let pieces = pieces_of(&doc.path, &text)
            .into_iter()
            .map(|(embedded, shown)| Piece::of(&emb.embed(&embedded), shown))
            .collect();
        VecDoc {
            path: doc.path.clone(),
            size: doc.size,
            modified_ns: doc.modified_ns,
            kind: doc.kind,
            pieces,
        }
    };
    let mut since_checkpoint = 0;
    for batch in todo.chunks(BATCH) {
        if ctrl.cancel.load(Ordering::Relaxed) {
            report.cancelled = true;
            break;
        }
        let made: Vec<VecDoc> = match &pool {
            Some(pool) => pool.install(|| {
                use rayon::prelude::*;
                batch.par_iter().map(|&i| embed_doc(i)).collect()
            }),
            None => batch.iter().map(|&i| embed_doc(i)).collect(),
        };
        report.embedded += made.len() as u64;
        ctrl.done.fetch_add(made.len() as u64, Ordering::Relaxed);
        out.docs.extend(made);
        since_checkpoint += batch.len();
        if since_checkpoint >= 1000 {
            since_checkpoint = 0;
            checkpoint(&out);
        }
    }
    report.left = todo.len() as u64 - report.embedded;
    report.files = out.docs.len() as u64;
    report.seconds = started.elapsed().as_secs_f64();
    (out, report)
}

// ---------------------------------------------------------------- search

#[derive(Debug, Clone, serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MeaningQuery {
    pub query: String,
    /// Only these kinds ("pdf", "office", ...); empty for all.
    #[serde(default)]
    pub kinds: Vec<String>,
    /// Only files below this folder.
    #[serde(default)]
    pub folder: Option<String>,
    #[serde(default = "default_limit")]
    pub limit: usize,
    /// Files less alike than this (cosine) are left out.
    #[serde(default = "default_min_score")]
    pub min_score: f32,
}

fn default_limit() -> usize {
    50
}

/// all-MiniLM-L6-v2 puts unrelated texts at about 0 to 0.2 and texts about the same thing at 0.4 and above.
pub const DEFAULT_MIN_SCORE: f32 = 0.3;

fn default_min_score() -> f32 {
    DEFAULT_MIN_SCORE
}

/// A file found by meaning; the same fields as a word hit, so the app shows both alike.
#[derive(Debug, Clone, serde::Serialize)]
pub struct MeaningHit {
    pub path: String,
    pub name: String,
    pub size: u64,
    pub modified: Option<i64>,
    pub kind: &'static str,
    /// Cosine, 0 to 1 (1 = the same meaning).
    pub score: f64,
    pub snippet: String,
}

fn under(path: &str, folder: &str) -> bool {
    let p = path.replace('/', "\\").to_lowercase();
    let f = folder
        .replace('/', "\\")
        .trim_end_matches('\\')
        .to_lowercase();
    p.len() > f.len() && p.starts_with(&f) && p[f.len()..].starts_with('\\')
}

/// The files whose vectors are closest to the unit vector `qv`, best first. Files no longer in `content` are left
/// out (their vectors go at the next update).
pub fn search(
    vectors: &VectorIndex,
    content: &ContentIndex,
    qv: &[f32],
    q: &MeaningQuery,
) -> (Vec<MeaningHit>, usize) {
    let present: HashMap<String, usize> = content
        .docs
        .iter()
        .enumerate()
        .map(|(i, d)| (key(&d.path), i))
        .collect();
    // The folder as the index has it (long names, no \\?\ prefix), as search inside files does: a short 8.3 name
    // or another spelling of the same folder still matches.
    let folder = q
        .folder
        .as_deref()
        .map(str::trim)
        .filter(|f| !f.is_empty())
        .map(|f| {
            super::content::canonical(Path::new(f))
                .to_string_lossy()
                .into_owned()
        });
    let mut scored: Vec<(f32, usize, &VecDoc)> = Vec::new();
    for v in &vectors.docs {
        let Some(&i) = present.get(&key(&v.path)) else {
            continue;
        };
        let kind = Kind::from_u8(v.kind).as_str();
        if !q.kinds.is_empty() && !q.kinds.iter().any(|k| k.eq_ignore_ascii_case(kind)) {
            continue;
        }
        if let Some(f) = folder.as_deref() {
            if !under(&v.path, f) {
                continue;
            }
        }
        let (best, at) = v
            .pieces
            .iter()
            .enumerate()
            .map(|(n, p)| (p.score(qv), n))
            .fold((f32::NEG_INFINITY, 0), |a, b| if b.0 > a.0 { b } else { a });
        if best >= q.min_score {
            scored.push((best, at, v));
            let _ = i;
        }
    }
    scored.sort_by(|a, b| b.0.total_cmp(&a.0));
    let total = scored.len();
    let hits = scored
        .into_iter()
        .take(q.limit.max(1))
        .map(|(score, at, v)| {
            let doc = &content.docs[present[&key(&v.path)]];
            MeaningHit {
                path: doc.path.clone(),
                name: doc.name().to_owned(),
                size: doc.size,
                modified: doc.modified(),
                kind: doc.kind().as_str(),
                score: (score.clamp(0.0, 1.0) as f64 * 1000.0).round() / 1000.0,
                snippet: v.pieces[at].snippet.clone(),
            }
        })
        .collect();
    (hits, total)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::search::content::{BuildControl, BuildOptions};
    use std::fs;

    /// A stand-in model for tests without the real one: words become fixed directions, and a few words that mean
    /// the same thing share one, so "rental contract" and "tenancy agreement" point the same way.
    struct FakeEmbedder;

    impl Embedder for FakeEmbedder {
        fn id(&self) -> &str {
            "fake@1"
        }

        fn embed(&self, text: &str) -> Vec<f32> {
            let mut v = vec![0f32; DIM];
            for w in basic_tokens(text) {
                let w = match w.as_str() {
                    "rental" | "tenancy" | "lease" => "lease",
                    "contract" | "agreement" => "agreement",
                    other => other,
                };
                let h = xxhash_rust::xxh3::xxh3_64(w.as_bytes());
                v[(h % DIM as u64) as usize] += 1.0;
            }
            normalize(&mut v);
            v
        }
    }

    fn content_of(dir: &Path) -> ContentIndex {
        let opts = BuildOptions {
            folders: vec![dir.to_string_lossy().into_owned()],
            ocr: false,
            ocr_language: None,
        };
        ContentIndex::build(None, &opts, &BuildControl::default())
            .unwrap()
            .0
    }

    fn query(text: &str) -> MeaningQuery {
        MeaningQuery {
            query: text.into(),
            kinds: vec![],
            folder: None,
            limit: 10,
            min_score: 0.3,
        }
    }

    fn names(hits: &[MeaningHit]) -> Vec<&str> {
        hits.iter().map(|h| h.name.as_str()).collect()
    }

    fn tiny_vocab() -> WordPiece {
        WordPiece::from_text(
            "[PAD]\n[UNK]\n[CLS]\n[SEP]\nhello\n,\n!\nworld\nun\n##aff\n##able\ncafe\nthe\n",
        )
        .unwrap()
    }

    #[test]
    fn wordpiece_cuts_words_into_the_longest_known_pieces() {
        let t = tiny_vocab();
        // lower case, punctuation apart, longest pieces first, accents gone, unknown words one [UNK]
        assert_eq!(
            t.encode("Hello, WORLD! unaffable Café xyz", 20),
            vec![2, 4, 5, 7, 6, 8, 9, 10, 11, 1, 3]
        );
        assert_eq!(t.pieces("hello hello hello", 2), vec![4, 4]);
        // ideographic space splits; NUL and zero-width space are dropped; Chinese characters stand alone
        assert_eq!(
            basic_tokens("a\u{3000}b\u{0}c\u{200b}d 中文"),
            vec!["a", "bcd", "中", "文"]
        );
    }

    #[test]
    fn the_maths_matches_its_definition() {
        assert!((erf(0.5) - 0.520_499_9).abs() < 1e-6);
        assert!((erf(-1.2) + 0.910_314).abs() < 1e-6);
        assert!((gelu(1.0) - 0.841_344_7).abs() < 1e-6);
        let mut s = vec![1.0, 2.0, 3.0];
        softmax(&mut s);
        assert!((s.iter().sum::<f32>() - 1.0).abs() < 1e-6 && s[2] > s[1]);
        assert_eq!(f16_to_f32(0x3c00), 1.0);
        assert_eq!(f16_to_f32(0xc000), -2.0);
        assert!((f16_to_f32(0x0001) - 5.960_464_5e-8).abs() < 1e-12);
        // the tiled product (with and without AVX2) equals the plain one, rows not a multiple of 8
        let (rows, inp, out) = (11, 13, 5);
        let x: Vec<f32> = (0..rows * inp)
            .map(|i| ((i * 37 % 11) as f32 - 5.0) / 3.0)
            .collect();
        let w: Vec<f32> = (0..out * inp)
            .map(|i| ((i * 13 % 7) as f32 - 3.0) / 2.0)
            .collect();
        let l = Linear::new(&w, (0..out).map(|i| i as f32).collect(), inp, out);
        let got = l.apply(&x, rows);
        for r in 0..rows {
            for o in 0..out {
                let want: f32 = (0..inp)
                    .map(|k| x[r * inp + k] * w[o * inp + k])
                    .sum::<f32>()
                    + l.b[o];
                assert!((got[r * out + o] - want).abs() < 1e-4, "{r},{o}");
            }
        }
        let mut plain = vec![0f32; rows * out];
        matmul(&x, rows, &l, &mut plain);
        assert_eq!(plain, got);
    }

    #[test]
    fn vectors_find_files_by_meaning_keep_unchanged_ones_and_survive_a_save() {
        let dir = tempfile::tempdir().unwrap();
        fs::write(
            dir.path().join("flat.txt"),
            "Tenancy agreement for the flat on Harbour Street.",
        )
        .unwrap();
        fs::write(
            dir.path().join("cake.txt"),
            "Mix flour, sugar and eggs; bake for forty minutes.",
        )
        .unwrap();
        fs::write(
            dir.path().join("notes.md"),
            "Meeting notes about the garden fence.",
        )
        .unwrap();
        let content = content_of(dir.path());
        let ctrl = UpdateControl::default();
        let (vectors, report) = update(&content, None, &FakeEmbedder, &ctrl, 2, |_| {});
        assert_eq!((report.embedded, report.reused, report.files), (3, 0, 3));
        assert_eq!(ctrl.done.load(Ordering::Relaxed), 3);

        let qv = FakeEmbedder.embed("rental contract");
        let (hits, total) = search(&vectors, &content, &qv, &query("rental contract"));
        assert_eq!(names(&hits), vec!["flat.txt"], "{hits:?}");
        assert_eq!(total, 1);
        assert!(
            hits[0].snippet.starts_with("Tenancy agreement"),
            "{}",
            hits[0].snippet
        );
        assert!(hits[0].score > 0.3 && hits[0].score <= 1.0);

        // kinds and folder narrow the results
        let mut q = query("rental contract");
        q.kinds = vec!["pdf".into()];
        assert!(search(&vectors, &content, &qv, &q).0.is_empty());
        q.kinds = vec!["text".into()];
        q.folder = Some(dir.path().to_string_lossy().into_owned());
        assert_eq!(search(&vectors, &content, &qv, &q).0.len(), 1);
        q.folder = Some("C:\\Elsewhere".into());
        assert!(search(&vectors, &content, &qv, &q).0.is_empty());

        // saved and read back the same; a damaged file is refused
        let file = dir.path().join("idx").join("content-index.vec");
        vectors.save(&file).unwrap();
        let back = VectorIndex::load(&file).unwrap();
        assert_eq!(back.docs.len(), 3);
        assert_eq!(back.model, "fake@1");
        assert_eq!(back.docs[0].pieces[0].q, vectors.docs[0].pieces[0].q);
        let mut bytes = fs::read(&file).unwrap();
        let mid = bytes.len() / 2;
        bytes[mid] ^= 0x55;
        fs::write(&file, &bytes).unwrap();
        assert!(VectorIndex::load(&file).is_err());

        // unchanged files keep their vectors; a changed, a new and a removed file are handled
        std::thread::sleep(std::time::Duration::from_millis(20));
        fs::write(
            dir.path().join("cake.txt"),
            "Lease contract for a bakery unit.",
        )
        .unwrap();
        fs::remove_file(dir.path().join("notes.md")).unwrap();
        fs::write(dir.path().join("new.txt"), "A list of birds seen in May.").unwrap();
        let opts = BuildOptions {
            folders: vec![dir.path().to_string_lossy().into_owned()],
            ocr: false,
            ocr_language: None,
        };
        let content2 = ContentIndex::build(Some(&content), &opts, &BuildControl::default())
            .unwrap()
            .0;
        let (v2, r2) = update(
            &content2,
            Some(&back),
            &FakeEmbedder,
            &UpdateControl::default(),
            1,
            |_| {},
        );
        assert_eq!(
            (r2.embedded, r2.reused, r2.removed, r2.files),
            (2, 1, 1, 3),
            "{r2:?}"
        );
        let (hits, _) = search(&v2, &content2, &qv, &query("rental contract"));
        let mut found = names(&hits);
        found.sort();
        assert_eq!(found, vec!["cake.txt", "flat.txt"]);

        // vectors of another model are all made again
        let mut other = v2.clone();
        other.model = "another".into();
        let (_, r3) = update(
            &content2,
            Some(&other),
            &FakeEmbedder,
            &UpdateControl::default(),
            1,
            |_| {},
        );
        assert_eq!((r3.embedded, r3.reused), (3, 0));
    }

    #[test]
    fn a_stopped_update_keeps_what_it_did() {
        let dir = tempfile::tempdir().unwrap();
        for i in 0..(BATCH + 5) {
            fs::write(
                dir.path().join(format!("f{i}.txt")),
                format!("file number {i}"),
            )
            .unwrap();
        }
        let content = content_of(dir.path());
        let ctrl = UpdateControl::default();
        ctrl.cancel.store(true, Ordering::Relaxed);
        let (v, r) = update(&content, None, &FakeEmbedder, &ctrl, 1, |_| {});
        assert!(r.cancelled);
        assert_eq!((r.embedded, r.left, v.docs.len()), (0, BATCH as u64 + 5, 0));
        // the next update does the rest
        let (v, r) = update(
            &content,
            Some(&v),
            &FakeEmbedder,
            &UpdateControl::default(),
            1,
            |_| {},
        );
        assert!(!r.cancelled);
        assert_eq!((r.embedded, v.docs.len()), (BATCH as u64 + 5, BATCH + 5));
    }

    #[test]
    fn a_file_is_cut_into_pieces_that_start_with_its_name() {
        let text = (0..400)
            .map(|i| format!("w{i}"))
            .collect::<Vec<_>>()
            .join(" ");
        let p = pieces_of("C:\\Docs\\tenancy_agreement-2024.pdf", &text);
        assert_eq!(p.len(), MAX_PIECES);
        assert!(p[0].0.starts_with("tenancy agreement 2024. w0 w1"));
        assert!(p[0].1.starts_with("w0 w1"));
        assert!(p[1].0.starts_with(&format!("w{PIECE_WORDS} ")));
        // a file without text is known by its name
        assert_eq!(
            pieces_of("C:\\a\\lease.pdf", ""),
            vec![("lease".to_string(), String::new())]
        );
    }

    /// The real model, when a test run has it: `WINHANCE_TEST_SEMANTIC_MODEL` names a folder with
    /// `model.safetensors` and `vocab.txt` of all-MiniLM-L6-v2. Skipped (passes) without it.
    #[test]
    fn real_model_finds_a_tenancy_agreement_by_rental_contract() {
        let Some(dir) = std::env::var_os("WINHANCE_TEST_SEMANTIC_MODEL").map(PathBuf::from) else {
            eprintln!("skipped: WINHANCE_TEST_SEMANTIC_MODEL is not set");
            return;
        };
        let model = MiniLm::load(&dir).unwrap();
        // The tokenizer agrees with the model's own (Hugging Face tokenizers, tokenizer.json).
        assert_eq!(
            model.tokenizer().encode("Tenancy agreement, Café!", 126),
            vec![101, 2702, 11656, 3820, 1010, 7668, 999, 102]
        );
        assert_eq!(
            model
                .tokenizer()
                .encode("Hello, WORLD! unaffable xyz\u{200b}中文 naïve résumé", 126),
            vec![
                101, 7592, 1010, 2088, 999, 14477, 20961, 3468, 1060, 2100, 2480, 1746, 1861,
                15743, 13746, 102
            ]
        );
        // The same numbers as a PyTorch run of the same weights (layer_norm, exact GELU, softmax, mean pooling).
        let r = model.embed_text("rental contract");
        let t = model.embed_text("Tenancy agreement for the flat.");
        assert!((r.iter().map(|x| x * x).sum::<f32>() - 1.0).abs() < 1e-4);
        for (got, want) in r
            .iter()
            .zip([0.00172, 0.05385, 0.00906, 0.02574, -0.06391, 0.05301])
        {
            assert!((got - want).abs() < 2e-4, "{:?}", &r[..6]);
        }
        let cos: f32 = r.iter().zip(&t).map(|(a, b)| a * b).sum();
        let long = (0..200)
            .map(|i| format!("word{i}"))
            .collect::<Vec<_>>()
            .join(" ");
        let clock = Instant::now();
        let _ = model.embed_text(&long);
        eprintln!("one 128-token piece: {:?} on one thread", clock.elapsed());
        assert!((cos - 0.53799).abs() < 1e-3, "{cos}");

        let docs = tempfile::tempdir().unwrap();
        fs::write(
            docs.path().join("flat-papers.txt"),
            "Tenancy agreement between the landlord and the tenant for the flat at 12 Harbour Street. \
             The monthly rent is due on the first day of each month.",
        )
        .unwrap();
        fs::write(
            docs.path().join("cake.txt"),
            "Mix the flour, sugar and eggs, then bake the cake for forty minutes.",
        )
        .unwrap();
        fs::write(
            docs.path().join("trip.txt"),
            "Our holiday itinerary: train to the coast, two nights by the sea, hiking on Sunday.",
        )
        .unwrap();
        fs::write(
            docs.path().join("car.txt"),
            "The car needs new tyres and an oil change before winter.",
        )
        .unwrap();
        let content = content_of(docs.path());
        let (vectors, report) =
            update(&content, None, &model, &UpdateControl::default(), 2, |_| {});
        assert_eq!(report.embedded, 4);
        let qv = model.embed_text("rental contract");
        let mut q = query("rental contract");
        q.min_score = DEFAULT_MIN_SCORE;
        let (hits, _) = search(&vectors, &content, &qv, &q);
        eprintln!("rental contract -> {hits:?}");
        assert_eq!(names(&hits).first(), Some(&"flat-papers.txt"), "{hits:?}");
        assert!(!names(&hits).contains(&"cake.txt"), "{hits:?}");
    }
}
