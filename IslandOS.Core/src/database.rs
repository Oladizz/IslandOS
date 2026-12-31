use rusqlite::{Connection, Result};
use std::path::Path;
use std::sync::Mutex;

use crate::ffi::lock_or_recover;

::lazy_static::lazy_static! {
    // 100% Local, secure SQLite connection. No cloud syncing, no external network calls.
    static ref DB_CONN: Mutex<Option<Connection>> = Mutex::new(None);
}

fn initialize_schema(conn: &Connection) -> Result<()> {
    // Initialize tables for our tabs (Tasks, Clipboard History, Activity)
    conn.execute(
        "CREATE TABLE IF NOT EXISTS clipboard_history (
            id INTEGER PRIMARY KEY,
            content TEXT NOT NULL,
            item_type TEXT NOT NULL,
            timestamp DATETIME DEFAULT CURRENT_TIMESTAMP
        )",
        [],
    )?;

    conn.execute(
        "CREATE TABLE IF NOT EXISTS tasks (
            id INTEGER PRIMARY KEY,
            title TEXT NOT NULL,
            assignee TEXT,
            due_date TEXT,
            is_completed BOOLEAN DEFAULT 0
        )",
        [],
    )?;

    conn.execute(
        "CREATE TABLE IF NOT EXISTS activity_log (
            id INTEGER PRIMARY KEY,
            app_name TEXT NOT NULL,
            duration_seconds INTEGER NOT NULL,
            log_date DATE DEFAULT CURRENT_DATE
        )",
        [],
    )?;

    Ok(())
}

/// Isolated local SQLite database handle for testable and configurable persistence.
pub struct LocalDatabase {
    conn: Connection,
}

impl LocalDatabase {
    /// Opens (or creates) a SQLite database at `path` and initializes the schema.
    pub fn open(path: impl AsRef<Path>) -> Result<Self> {
        let conn = Connection::open(path)?;
        initialize_schema(&conn)?;
        Ok(Self { conn })
    }

    /// Opens an isolated in-memory SQLite database and initializes the schema.
    pub fn open_in_memory() -> Result<Self> {
        let conn = Connection::open_in_memory()?;
        initialize_schema(&conn)?;
        Ok(Self { conn })
    }

    /// Saves a clipboard item to the `clipboard_history` table.
    pub fn save_clipboard_item(&self, content: &str, item_type: &str) -> Result<()> {
        self.conn.execute(
            "INSERT INTO clipboard_history (content, item_type) VALUES (?1, ?2)",
            [content, item_type],
        )?;
        Ok(())
    }

    /// Exposes the underlying SQLite connection for queries.
    pub fn connection(&self) -> &Connection {
        &self.conn
    }
}

/// Initializes the local-first SQLite database at the default local path.
pub fn init_db() -> Result<()> {
    // We store the DB strictly on the local machine (e.g., AppData directory)
    // For this blueprint, we'll use a file named "islandos_local.db"
    init_db_at(Path::new("islandos_local.db"))
}

/// Initializes the global local SQLite database at a configurable path.
pub fn init_db_at(path: impl AsRef<Path>) -> Result<()> {
    let db = LocalDatabase::open(path)?;
    *lock_or_recover(&DB_CONN) = Some(db.conn);
    println!("100% Local Database Initialized successfully.");
    Ok(())
}

/// Initializes the global local SQLite database backed by an in-memory store.
pub fn init_db_in_memory() -> Result<()> {
    let db = LocalDatabase::open_in_memory()?;
    *lock_or_recover(&DB_CONN) = Some(db.conn);
    Ok(())
}

/// Helper function to save a clipboard item to the local database
pub fn save_clipboard_item(content: &str, item_type: &str) -> Result<()> {
    let guard = lock_or_recover(&DB_CONN);
    if let Some(ref conn) = *guard {
        conn.execute(
            "INSERT INTO clipboard_history (content, item_type) VALUES (?1, ?2)",
            [content, item_type],
        )?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn open_in_memory_creates_expected_tables() {
        let db = LocalDatabase::open_in_memory().expect("in-memory DB should initialize");

        for table in ["clipboard_history", "tasks", "activity_log"] {
            let exists: i64 = db
                .connection()
                .query_row(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = ?1",
                    [table],
                    |row| row.get(0),
                )
                .expect("table lookup query should succeed");
            assert_eq!(exists, 1, "Expected table `{table}` to be created");
        }
    }

    #[test]
    fn save_clipboard_item_inserts_rows_into_clipboard_history() {
        let db = LocalDatabase::open_in_memory().expect("in-memory DB should initialize");
        db.save_clipboard_item("#F5A623", "hex_color")
            .expect("insert hex_color should succeed");
        db.save_clipboard_item("https://example.com", "url")
            .expect("insert url should succeed");

        let mut stmt = db
            .connection()
            .prepare("SELECT content, item_type FROM clipboard_history ORDER BY id ASC")
            .expect("prepare should succeed");
        let rows: Vec<(String, String)> = stmt
            .query_map([], |row| Ok((row.get(0)?, row.get(1)?)))
            .expect("query should succeed")
            .map(|r| r.expect("row decode should succeed"))
            .collect();

        assert_eq!(
            rows,
            vec![
                ("#F5A623".to_string(), "hex_color".to_string()),
                ("https://example.com".to_string(), "url".to_string()),
            ]
        );
    }

    #[test]
    fn open_returns_err_without_panicking_on_invalid_path() {
        let invalid_path = std::env::temp_dir()
            .join("islandos_nonexistent_parent_dir_9f8e7d6c")
            .join("nested")
            .join("islandos_test.db");

        let res = LocalDatabase::open(&invalid_path);
        assert!(
            res.is_err(),
            "Opening a database inside a nonexistent directory must return Err without panicking"
        );
    }

    #[test]
    fn global_init_db_in_memory_and_save_clipboard_item_work() {
        init_db_in_memory().expect("global in-memory init should succeed");
        save_clipboard_item("hello world", "text").expect("global save should succeed");

        let guard = lock_or_recover(&DB_CONN);
        let conn = guard.as_ref().expect("global connection should be initialized");
        let count: i64 = conn
            .query_row(
                "SELECT COUNT(*) FROM clipboard_history WHERE content = 'hello world' AND item_type = 'text'",
                [],
                |row| row.get(0),
            )
            .expect("query should succeed");
        assert_eq!(count, 1);
    }
}
