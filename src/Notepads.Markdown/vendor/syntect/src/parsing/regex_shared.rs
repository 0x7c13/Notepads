// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in this vendored crate for upstream license information.

//! Optional reuse for deserialized grammar patterns. Dynamic backreferences
//! never enter this index. Keys and table slots are bounded; compiled regexes
//! remain owned by their grammar cells, not by this process-wide weak index.

use std::collections::HashMap;
use std::error::Error;
use std::sync::{Arc, Mutex, OnceLock, Weak};

const MAX_ENTRIES: usize = 8192;
const INITIAL_ENTRIES: usize = 64;
const MAX_KEY_BYTES: usize = 1024 * 1024;
const MAX_KEY_LENGTH: usize = 16 * 1024;
const SWEEP_INTERVAL: u8 = 64;

// The only caller uses one fixed backend/build profile and builder function.
// No caller-supplied options enter compilation. A different configurable
// factory must use a separate index or add its full effective options to keys.
static INDEX: OnceLock<Mutex<Index<fancy_regex::Regex>>> = OnceLock::new();

struct Index<T> {
    entries: HashMap<String, Weak<T>>,
    key_bytes: usize,
    enabled: bool,
    sweep_cooldown: u8,
}

impl<T> Index<T> {
    fn new() -> Self {
        let mut entries = HashMap::new();
        // Start small for documents using only one grammar. Growth is fallible
        // and stops at the same slot bound; no insertion grows the table itself.
        let enabled = entries.try_reserve(INITIAL_ENTRIES).is_ok()
            && entries.capacity() >= INITIAL_ENTRIES
            && entries.capacity() <= MAX_ENTRIES * 2;
        if !enabled {
            entries = HashMap::new();
        }
        Self {
            entries,
            key_bytes: 0,
            enabled,
            sweep_cooldown: 0,
        }
    }

    fn lookup(&self, expression: &str) -> Option<Arc<T>> {
        self.entries.get(expression).and_then(Weak::upgrade)
    }

    fn publish(&mut self, key: &mut Option<String>, value: &Arc<T>) -> Option<Arc<T>> {
        let expression = key.as_ref()?;
        if let Some(existing) = self.lookup(expression) {
            return Some(existing);
        }
        if !self.enabled {
            return None;
        }
        // Reuse an expired entry's original allocation without adding its key
        // capacity twice. Only Weak handles can be retired under this lock.
        if let Some(entry) = self.entries.get_mut(expression.as_str()) {
            *entry = Arc::downgrade(value);
            self.sweep_cooldown = 0;
            return None;
        }
        let requested = expression.capacity();
        if self.entries.len() == MAX_ENTRIES || requested > MAX_KEY_BYTES - self.key_bytes {
            // A full, live table must not cause an O(slots) sweep on every
            // rejection. Optional reuse can miss while this cooldown runs.
            if self.sweep_cooldown != 0 {
                self.sweep_cooldown -= 1;
                return None;
            }
            self.sweep_cooldown = SWEEP_INTERVAL - 1;
            let key_bytes = &mut self.key_bytes;
            self.entries.retain(|expression, value| {
                if value.strong_count() == 0 {
                    *key_bytes -= expression.capacity();
                    false
                } else {
                    true
                }
            });
        }
        if self.entries.len() < MAX_ENTRIES && requested <= MAX_KEY_BYTES - self.key_bytes {
            if self.entries.len() == self.entries.capacity() {
                let target = self.entries.capacity().saturating_mul(2).min(MAX_ENTRIES);
                if self
                    .entries
                    .try_reserve(target - self.entries.len())
                    .is_err()
                {
                    return None;
                }
                if self.entries.capacity() > MAX_ENTRIES * 2 {
                    self.enabled = false;
                    self.entries = HashMap::new();
                    self.key_bytes = 0;
                    return None;
                }
            }
            self.key_bytes += requested;
            self.entries
                .insert(key.take().unwrap(), Arc::downgrade(value));
            self.sweep_cooldown = 0;
        }
        None
    }
}

pub(super) fn compile(
    expression: &str,
    build: impl FnOnce() -> Result<fancy_regex::Regex, Box<dyn Error + Send + Sync + 'static>>,
) -> Result<Arc<fancy_regex::Regex>, Box<dyn Error + Send + Sync + 'static>> {
    if expression.len() > MAX_KEY_LENGTH {
        return build().map(Arc::new);
    }
    let index = INDEX.get_or_init(|| Mutex::new(Index::new()));
    if let Ok(guard) = index.lock() {
        if let Some(value) = guard.lookup(expression) {
            return Ok(value);
        }
    }
    // Compilation errors and control state are never stored. Both compilation
    // and destruction of a losing concurrent compilation happen outside locks.
    let value = Arc::new(build()?);
    let mut key = String::new();
    if key.try_reserve_exact(expression.len()).is_err() || key.capacity() > MAX_KEY_BYTES {
        return Ok(value);
    }
    key.push_str(expression);
    let mut key = Some(key);
    let winner = match index.lock() {
        Ok(mut guard) => guard.publish(&mut key, &value),
        Err(_) => None, // Optional reuse must not poison lexical processing.
    };
    if let Some(winner) = winner {
        drop(value);
        Ok(winner)
    } else {
        Ok(value)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn publish(index: &mut Index<String>, key: &str, value: &Arc<String>) -> Option<Arc<String>> {
        index.publish(&mut Some(key.to_owned()), value)
    }

    #[test]
    fn shares_existing_owner_without_pinning_it() {
        let mut index = Index::new();
        let first = Arc::new("first".to_owned());
        assert!(publish(&mut index, "same", &first).is_none());
        let bytes = index.key_bytes;
        let other = Arc::new("other".to_owned());
        let hit = publish(&mut index, "same", &other).unwrap();
        assert!(Arc::ptr_eq(&first, &hit));
        assert_eq!(index.key_bytes, bytes);
        drop(first);
        drop(hit);
        assert!(index.lookup("same").is_none());
        assert!(publish(&mut index, "same", &other).is_none());
        assert_eq!(index.key_bytes, bytes);
        assert!(Arc::ptr_eq(&other, &index.lookup("same").unwrap()));
    }

    #[test]
    fn bounded_slots_and_dead_keys_are_reused() {
        let mut index = Index::new();
        let owner = Arc::new(String::new());
        for number in 0..MAX_ENTRIES + 5 {
            publish(&mut index, &format!("key-{number}"), &owner);
        }
        assert_eq!(index.entries.len(), MAX_ENTRIES);
        assert!(index.entries.capacity() <= MAX_ENTRIES * 2);
        assert!(index.key_bytes <= MAX_KEY_BYTES);
        drop(owner);
        let next = Arc::new("next".to_owned());
        for _ in 0..SWEEP_INTERVAL {
            publish(&mut index, "after-retirement", &next);
            if index.lookup("after-retirement").is_some() {
                break;
            }
        }
        assert_eq!(index.entries.len(), 1);
        assert_eq!(index.key_bytes, "after-retirement".len());
        assert_eq!(index.sweep_cooldown, 0);
    }

    #[test]
    fn successful_recovery_resets_failed_admission_cooldown() {
        let mut index = Index::new();
        let owner = Arc::new(String::new());
        for number in 0..MAX_ENTRIES {
            publish(&mut index, &format!("key-{number}"), &owner);
        }
        drop(owner);
        let next = Arc::new("next".to_owned());
        publish(&mut index, "after-sweep", &next);
        assert_eq!(index.sweep_cooldown, 0);
        assert_eq!(index.entries.len(), 1);

        for number in 1..MAX_ENTRIES {
            publish(&mut index, &format!("next-{number}"), &next);
        }
        drop(next);
        let last = Arc::new("last".to_owned());
        publish(&mut index, "next-sweep", &last);
        assert_eq!(index.entries.len(), 1);
        assert_eq!(index.sweep_cooldown, 0);
    }

    #[test]
    fn key_capacity_is_bounded_independently_of_slot_count() {
        let mut index = Index::new();
        let owner = Arc::new(String::new());
        for number in 0..256 {
            let key = format!("{number:05}{}", "x".repeat(MAX_KEY_LENGTH - 5));
            publish(&mut index, &key, &owner);
        }
        assert!(index.entries.len() <= MAX_KEY_BYTES / MAX_KEY_LENGTH);
        assert!(index.key_bytes <= MAX_KEY_BYTES);
    }
}
