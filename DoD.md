### 🪟 1. Window Architecture & UI Physics
- [x] The window is borderless, frameless, and anchors perfectly to the top-center of the primary monitor.
- [x] The window remains strictly on top of all other windows (`HWND_TOPMOST`), including full-screen applications.
- [x] The background utilizes hardware-accelerated translucency (Windows 11 Mica Alt / Acrylic backdrop).
- [x] Expanding and collapsing animations use independent, 120Hz+ physics-based spring curves (no stiff, linear sliding).
- [x] **Predictive Peek:** The island slightly expands predictively when the system detects upward mouse velocity approaching the top bezel.

### 🖱️ 2. Global Interactions & Focus Management
- [x] **Zero-Focus Stealing:** Interacting with the island (expanding it, clicking buttons, scrolling) does **not** steal keyboard focus from the user's active background application (e.g., you can expand the island while actively typing in Word, and your cursor stays in Word).
- [x] **Auto-Dismiss:** Clicking anywhere outside the expanded island automatically collapses it, *without* swallowing or blocking that click from reaching the app behind it.
- [x] A customizable global hotkey (e.g., `Alt+Space`) successfully toggles the island's expanded/collapsed state instantly, regardless of what app is currently open.

### 📋 3. Module: Smart Clipboard
- [x] Automatically captures text, links, and images copied from any application in the background.
- [x] **Smart Parsing:** Copied items are automatically categorized (Hex colors render color swatches, URLs fetch favicons, code is formatted).
- [x] **Image OCR:** Copied images/screenshots automatically process through local OCR, making the text within the images searchable.
- [x] **Injection:** Clicking a clipboard item successfully injects/pastes it directly into the user's active window and instantly collapses the island.

### ☑️ 4. Module: Tasks
- [x] Supports Natural Language Processing input (e.g., typing *"Send invoice tomorrow at 5pm"* automatically extracts the due date/time and leaves the title clean).
- [x] Tasks can be checked off (applying strike-through styling) and re-ordered via drag-and-drop.
- [x] Task state is saved locally to a database (SQLite) and persists across application restarts.

### 📅 5. Module: Calendar
- [x] Syncs seamlessly via OAuth with at least one major provider (Google Calendar or Microsoft 365/Outlook).
- [x] The UI renders a flawless monthly grid, calculating leap years and day offsets correctly, with smooth horizontal scrolling between months.
- [x] **Meeting Extraction:** Upcoming events automatically parse video conferencing links (Zoom, Teams, Meet) and surface a 1-click "Join" button on the UI 5 minutes before the meeting starts.

### 🖼️ 6. Module: The Shelf (Drop Zone)
- [x] Acts as a universal Windows OLE Drop Target, accepting files, images, and text dragged from Windows Explorer or other apps into the island.
- [x] Renders accurate file thumbnails for dropped items.
- [x] Acts as an OLE Drag Source: Items in the Shelf can be seamlessly dragged *out* and dropped into other applications (e.g., dragging an image from the Shelf directly into a Photoshop canvas).

### ⏱️ 7. Module: Pomodoro
- [x] Features a perfectly accurate 25-minute countdown timer with Play, Pause, and Reset functionality.
- [x] Triggers a native Windows Toast Notification and an audio chime when the time expires, even if the island is collapsed.

### 🎵 8. Module: Media (Spotify/Global)
- [x] Hooks into Windows System Media Transport Controls (SMTC) to accurately display currently playing metadata (Artist, Title, high-res Album Art) from any media app.
- [x] Play, Pause, and Skip buttons successfully control the active system media player.
- [x] **Live Waveform:** The top bar features a live, real-time audio visualizer derived from the system's WASAPI audio output loopback (bouncing in sync with the music).

### 🚀 9. Performance & System (Non-Functional Requirements)
- [x] CPU usage remains strictly under **2%** while the island is collapsed and idle in the background.
- [x] Base RAM consumption remains under **150MB** (AI models for OCR/NLP must be loaded dynamically out-of-process and spun down when not in use).
- [x] **Local-First:** The application opens, switches tabs, and renders the UI instantly (sub-16ms frame times). It must never show a loading spinner while waiting for a cloud network request; all syncing must happen asynchronously in the background.