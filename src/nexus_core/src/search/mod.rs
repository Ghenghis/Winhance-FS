//! Search: the instant file-name index (`name_index`) and a Tantivy full-text engine.

pub mod activity;
pub(crate) mod mft_raw;
pub mod name_index;
#[cfg(feature = "fulltext")]
mod tantivy_engine;
pub mod undelete;
pub mod usn;

pub use name_index::{NameIndex, Query as NameQuery};
#[cfg(feature = "fulltext")]
pub use tantivy_engine::{SearchEngine, SearchQuery, SearchResult};
