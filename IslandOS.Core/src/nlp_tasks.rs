use regex::Regex;
use std::sync::OnceLock;

fn assignee_regex() -> Option<&'static Regex> {
    static RE: OnceLock<Option<Regex>> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"(?i)\bwith\s+([A-Z][a-z]+)\b").ok())
        .as_ref()
}

fn time_regex() -> Option<&'static Regex> {
    static RE: OnceLock<Option<Regex>> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(r"(?i)\b(tomorrow|today|next \w+)\s+(at\s+\d{1,2}(am|pm)?)\b").ok()
    })
    .as_ref()
}

fn meeting_regex() -> Option<&'static Regex> {
    static RE: OnceLock<Option<Regex>> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"(?i)\b(meet|call|zoom|teams)\b").ok())
        .as_ref()
}

fn meet_link_regex() -> Option<&'static Regex> {
    static RE: OnceLock<Option<Regex>> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(
            r"https://(meet\.google\.com|zoom\.us/j/|teams\.microsoft\.com/l/meetup-join/)[^\s]+",
        )
        .ok()
    })
    .as_ref()
}

pub struct ParsedTask {
    pub original_input: String,
    pub clean_title: String,
    pub date_time: Option<String>,
    pub assignee: Option<String>,
    pub is_meeting: bool,
}

/// Parses natural language input into a structured task and calendar event.
/// Example input: "Review PR with Ana tomorrow at 4pm"
pub fn parse_task_input(input: &str) -> ParsedTask {
    let mut clean_title = input.to_string();
    let mut date_time = None;
    let mut assignee = None;
    let mut is_meeting = false;

    // 1. Extract Assignees (e.g., "with Ana", "@Ana")
    if let Some(re) = assignee_regex() {
        let title_snapshot = clean_title.clone();
        if let Some(captures) = re.captures(&title_snapshot) {
            if let (Some(full), Some(name)) = (captures.get(0), captures.get(1)) {
                assignee = Some(name.as_str().to_string());
                clean_title = clean_title.replace(full.as_str(), "").trim().to_string();
            }
        }
    }

    // 2. Extract Date/Time (e.g., "tomorrow at 4pm", "next Tuesday")
    if let Some(re) = time_regex() {
        let title_snapshot = clean_title.clone();
        if let Some(captures) = re.captures(&title_snapshot) {
            if let Some(full) = captures.get(0) {
                date_time = Some(full.as_str().to_string());
                clean_title = clean_title.replace(full.as_str(), "").trim().to_string();
            }
        }
    }

    // 3. Detect Meeting Intent
    if let Some(re) = meeting_regex() {
        if re.is_match(input) {
            is_meeting = true;
        }
    }

    ParsedTask {
        original_input: input.to_string(),
        clean_title,
        date_time,
        assignee,
        is_meeting,
    }
}

/// Scans calendar event descriptions for meeting links to generate the "One-Click Join" button.
pub fn extract_smart_links(event_description: &str) -> Option<String> {
    let re = meet_link_regex()?;
    re.captures(event_description)
        .and_then(|captures| captures.get(0))
        .map(|m| m.as_str().to_string())
}

// ==========================================
// 🧪 ADVANCED UNIT TESTS
// ==========================================
#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_nlp_parsing_standard_task() {
        let task = parse_task_input("Review PR with Ana tomorrow at 4pm");
        assert_eq!(task.assignee, Some("Ana".to_string()), "Failed to extract Assignee");
        assert_eq!(task.date_time, Some("tomorrow at 4pm".to_string()), "Failed to extract DateTime");
        assert_eq!(task.clean_title, "Review PR", "Failed to clean title");
        assert_eq!(task.is_meeting, false, "Incorrectly flagged as meeting");
    }

    #[test]
    fn test_nlp_parsing_meeting_intent() {
        let task = parse_task_input("Zoom call with David today at 10am");
        assert_eq!(task.assignee, Some("David".to_string()));
        assert_eq!(task.is_meeting, true, "Failed to detect meeting intent");
        assert_eq!(task.date_time, Some("today at 10am".to_string()));
    }

    #[test]
    fn test_smart_links_zoom_extraction() {
        let desc = "Here is the agenda. Join my meeting here: https://zoom.us/j/123456789 and let's talk";
        let link = extract_smart_links(desc);
        assert_eq!(link, Some("https://zoom.us/j/123456789".to_string()), "Failed to extract Zoom link");
    }
    
    #[test]
    fn test_smart_links_teams_extraction() {
        let desc = "Dial in via Teams: https://teams.microsoft.com/l/meetup-join/19%3ameeting_xyz";
        let link = extract_smart_links(desc);
        assert_eq!(link, Some("https://teams.microsoft.com/l/meetup-join/19%3ameeting_xyz".to_string()), "Failed to extract Teams link");
    }
}
