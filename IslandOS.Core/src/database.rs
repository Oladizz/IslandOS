use rusqlite::{Connection, Result};
use std::sync::Mutex;
use std::path::Path;

::lazy_static::lazy_static! {
    // 100% Local, secure SQLite connection. No cloud syncing, no external network calls.
    static ref DB_CONN: Mutex<Option<Connection>> = Mutex::new(None);
}

/// Initializes the local-first SQLite database.
pub fn init_db() {
    // We store the DB strictly on the local machine (e.g., AppData directory)
    // For this blueprint, we'll use a file named "islandos_local.db"
    let db_path = Path::new("islandos_local.db");
    
    let conn = Connection::open(db_path).expect("Failed to open local SQLite database");

    // Initialize tables for our tabs (Tasks, Clipboard History, Activity)
    conn.execute(
        "CREATE TABLE IF NOT EXISTS clipboard_history (
            id INTEGER PRIMARY KEY,
            content TEXT NOT NULL,
            item_type TEXT NOT NULL,
            timestamp DATETIME DEFAULT CURRENT_TIMESTAMP
        )",
        [],
    ).expect("Failed to create clipboard_history table");

    conn.execute(
        "CREATE TABLE IF NOT EXISTS tasks (
            id INTEGER PRIMARY KEY,
            title TEXT NOT NULL,
            assignee TEXT,
            due_date TEXT,
            is_completed BOOLEAN DEFAULT 0
        )",
        [],
    ).expect("Failed to create tasks table");

    conn.execute(
        "CREATE TABLE IF NOT EXISTS activity_log (
            id INTEGER PRIMARY KEY,
            app_name TEXT NOT NULL,
            duration_seconds INTEGER NOT NULL,
            log_date DATE DEFAULT CURRENT_DATE
        )",
        [],
    ).expect("Failed to create activity_log table");

    *DB_CONN.lock().unwrap() = Some(conn);
    println!("100% Local Database Initialized successfully.");
}

/// Helper function to save a clipboard item to the local database
pub fn save_clipboard_item(content: &str, item_type: &str) -> Result<()> {
    let guard = DB_CONN.lock().unwrap();
    if let Some(ref conn) = *guard {
        conn.execute(
            "INSERT INTO clipboard_history (content, item_type) VALUES (?1, ?2)",
            &[content, item_type],
        )?;
    }
    Ok(())
}
