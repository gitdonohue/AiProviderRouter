use std::collections::{HashMap, VecDeque};
use std::sync::{Mutex, OnceLock};

use serde_json::{Map, Value};
use sha2::{Digest, Sha256};

wit_bindgen::generate!({
    path: "../../wit",
    world: "plugin",
});

use exports::aiproviderrouter::plugins::transform::{
    Guest, HttpMessage, Outcome, RequestContext,
};
use aiproviderrouter::plugins::host;
use aiproviderrouter::plugins::types::{
    Annotations, Body, BodyEncoding, Header, Hook, HttpMessageChange, Level,
};

const MAX_SESSION_HEADER: usize = 512;
const MAX_AFFINITY_ENTRIES: usize = 2000;
const MAX_ANCHOR_LENGTH: usize = 128 * 1024;

struct SessionState {
    session_id: Option<String>,
    sse: SseParser,
}

struct PluginState {
    affinity: HashMap<String, String>,
    order: VecDeque<String>,
    requests: HashMap<String, SessionState>,
}

impl PluginState {
    fn new() -> Self {
        Self {
            affinity: HashMap::new(),
            order: VecDeque::new(),
            requests: HashMap::new(),
        }
    }

    fn get_affinity(&self, id: &str) -> Option<String> {
        self.affinity.get(id).cloned()
    }

    fn set_affinity(&mut self, response_id: String, session_id: String) {
        if response_id.is_empty() || session_id.is_empty() {
            return;
        }

        if self.affinity.contains_key(&response_id) {
            self.affinity.insert(response_id, session_id);
            return;
        }

        self.affinity.insert(response_id.clone(), session_id);
        self.order.push_back(response_id);
        while self.order.len() > MAX_AFFINITY_ENTRIES {
            if let Some(oldest) = self.order.pop_front() {
                self.affinity.remove(&oldest);
            }
        }
    }
}

fn state() -> &'static Mutex<PluginState> {
    static STATE: OnceLock<Mutex<PluginState>> = OnceLock::new();
    STATE.get_or_init(|| Mutex::new(PluginState::new()))
}

/// Minimal incremental server-sent-events parser mirroring the router's original accumulator.
/// It handles arbitrary chunk boundaries, CRLF, multiline `data:` fields and a UTF-8 BOM.
struct SseParser {
    line: Vec<u8>,
    data: String,
    has_data: bool,
    first_line: bool,
}

impl SseParser {
    fn new() -> Self {
        Self {
            line: Vec::new(),
            data: String::new(),
            has_data: false,
            first_line: true,
        }
    }

    fn feed(&mut self, chunk: &[u8], mut on_event: impl FnMut(&str)) {
        for &byte in chunk {
            if byte == b'\n' {
                self.process_line(&mut on_event);
            } else {
                self.line.push(byte);
            }
        }
    }

    fn complete(&mut self, mut on_event: impl FnMut(&str)) {
        if !self.line.is_empty() {
            self.process_line(&mut on_event);
        }
        self.dispatch(&mut on_event);
    }

    fn process_line(&mut self, on_event: &mut impl FnMut(&str)) {
        let mut line = std::mem::take(&mut self.line);
        if line.last() == Some(&b'\r') {
            line.pop();
        }

        if line.is_empty() {
            self.dispatch(on_event);
            return;
        }

        let mut start = 0;
        if self.first_line && line.starts_with(&[0xEF, 0xBB, 0xBF]) {
            start = 3;
        }
        self.first_line = false;

        let text = String::from_utf8_lossy(&line[start..]).into_owned();
        if let Some(value) = text.strip_prefix("data:") {
            let value = value.strip_prefix(' ').unwrap_or(value);
            if self.has_data {
                self.data.push('\n');
            }
            self.data.push_str(value);
            self.has_data = true;
        }
    }

    fn dispatch(&mut self, on_event: &mut impl FnMut(&str)) {
        if !self.has_data {
            return;
        }

        let payload = self.data.trim().to_string();
        self.data.clear();
        self.has_data = false;
        if !payload.is_empty() {
            on_event(&payload);
        }
    }
}

struct Component;

fn session_id_from_material(material: &str) -> String {
    let digest = Sha256::digest(material.as_bytes());
    let mut id = String::with_capacity(36);
    id.push_str("ses_");
    for byte in &digest[..16] {
        id.push_str(&format!("{byte:02x}"));
    }
    id
}

fn extract_response_id_from_value(value: &Value) -> Option<String> {
    let root = value.as_object()?;
    if let Some(response) = root.get("response").and_then(Value::as_object) {
        if let Some(id) = response.get("id").and_then(Value::as_str) {
            if !id.is_empty() {
                return Some(id.to_string());
            }
        }
    }
    if let Some(id) = root.get("id").and_then(Value::as_str) {
        if id.starts_with("resp_") {
            return Some(id.to_string());
        }
    }
    None
}

fn parse_sse_event(payload: &str) -> Option<String> {
    let trimmed = payload.trim();
    if trimmed.is_empty() || trimmed == "[DONE]" {
        return None;
    }
    let value: Value = serde_json::from_str(trimmed).ok()?;
    extract_response_id_from_value(&value)
}

impl SseParser {
    fn feed_response_id(&mut self, chunk: &[u8], found: &mut Option<String>) {
        self.feed(chunk, |event| {
            if found.is_none() {
                *found = parse_sse_event(event);
            }
        });
    }

    fn finish_response_id(&mut self, found: &mut Option<String>) {
        self.complete(|event| {
            if found.is_none() {
                *found = parse_sse_event(event);
            }
        });
    }
}

fn non_empty_string(object: &Map<String, Value>, name: &str) -> Option<String> {
    object
        .get(name)
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(str::to_string)
}

fn content_text_from_message(message: &Map<String, Value>) -> Option<String> {
    let mut text = String::new();

    if let Some(content) = message.get("content") {
        append_content_text(&mut text, content);
    }

    if text.is_empty() {
        if let Some(value) = message.get("text").and_then(Value::as_str) {
            if !value.trim().is_empty() {
                text.push_str(value);
            }
        }
    }

    if text.is_empty() {
        return None;
    }

    Some(text.chars().take(MAX_ANCHOR_LENGTH).collect())
}

fn append_content_text(builder: &mut String, content: &Value) {
    match content {
        Value::String(text) => builder.push_str(text),
        Value::Array(parts) => {
            for part in parts {
                if let Some(text) = part.as_str() {
                    builder.push_str(text);
                    continue;
                }
                let Some(object) = part.as_object() else {
                    continue;
                };
                if let Some(text) = object.get("text").and_then(Value::as_str) {
                    builder.push_str(text);
                    continue;
                }
                if let Some(kind) = object.get("type").and_then(Value::as_str) {
                    if !kind.is_empty() {
                        builder.push('[');
                        builder.push_str(kind);
                        builder.push(']');
                    }
                }
            }
        }
        _ => {}
    }
}

fn find_message_anchor(messages: &[Value]) -> Option<String> {
    let mut fallback: Option<&Value> = None;

    for message in messages {
        let Some(object) = message.as_object() else {
            continue;
        };
        let role = object.get("role").and_then(Value::as_str);
        if role.is_some_and(|role| role.eq_ignore_ascii_case("user")) {
            if let Some(content) = content_text_from_message(object) {
                if !content.trim().is_empty() {
                    return Some(content);
                }
            }
        }

        if fallback.is_none()
            && !role.is_some_and(|role| {
                role.eq_ignore_ascii_case("system") || role.eq_ignore_ascii_case("developer")
            })
        {
            fallback = Some(message);
        }
    }

    fallback.and_then(|message| {
        message
            .as_object()
            .and_then(content_text_from_message)
    })
}

fn find_input_anchor(input: &Value) -> Option<String> {
    match input {
        Value::String(text) if !text.trim().is_empty() => Some(text.clone()),
        Value::Array(items) => {
            let mut fallback: Option<String> = None;
            for item in items {
                let Some(object) = item.as_object() else {
                    continue;
                };
                let role = object.get("role").and_then(Value::as_str);
                if role.is_some_and(|role| role.eq_ignore_ascii_case("user")) {
                    if let Some(content) = content_text_from_message(object) {
                        if !content.trim().is_empty() {
                            return Some(content);
                        }
                    }
                }
                if fallback.is_none()
                    && !role.is_some_and(|role| {
                        role.eq_ignore_ascii_case("system")
                            || role.eq_ignore_ascii_case("developer")
                    })
                {
                    if let Some(content) = content_text_from_message(object) {
                        if !content.trim().is_empty() {
                            fallback = Some(content);
                        }
                    }
                }
            }
            fallback
        }
        _ => None,
    }
}

fn normalize_text(text: &str) -> String {
    text.replace("\r\n", "\n").replace('\r', "\n").trim().to_string()
}

fn derive_session(root: &Map<String, Value>, state: &PluginState) -> (String, &'static str) {
    if let Some(previous_id) = non_empty_string(root, "previous_response_id") {
        if let Some(mapped) = state.get_affinity(&previous_id) {
            return (mapped, "derived-previous-response");
        }
    }

    const KEY_FIELDS: [&str; 4] = [
        "prompt_cache_key",
        "session_id",
        "conversation_id",
        "thread_id",
    ];
    for field in KEY_FIELDS {
        if let Some(value) = non_empty_string(root, field) {
            return (
                session_id_from_material(&format!("field:{field}:{value}")),
                "derived-key",
            );
        }
    }

    if let Some(metadata) = root.get("metadata").and_then(Value::as_object) {
        const METADATA_FIELDS: [&str; 4] = [
            "session_id",
            "conversation_id",
            "thread_id",
            "prompt_cache_key",
        ];
        for field in METADATA_FIELDS {
            if let Some(value) = non_empty_string(metadata, field) {
                return (
                    session_id_from_material(&format!("metadata:{field}:{value}")),
                    "derived-key",
                );
            }
        }
    }

    let anchor = root
        .get("messages")
        .and_then(Value::as_array)
        .and_then(|messages| find_message_anchor(messages))
        .or_else(|| root.get("input").and_then(find_input_anchor));

    if let Some(anchor) = anchor {
        if !anchor.trim().is_empty() {
            return (
                session_id_from_material(&format!("conversation:{}", normalize_text(&anchor))),
                "derived-conversation",
            );
        }
    }

    let _ = state;
    (random_session_id(), "generated")
}

fn random_session_id() -> String {
    let high = host::random_u64();
    let low = host::random_u64();
    format!("ses_{high:016x}{low:016x}")
}

fn is_exempt(method: &str, path: &str) -> bool {
    let normalized = path.trim().trim_matches('/').to_ascii_lowercase();

    if normalized == "embeddings"
        || normalized.starts_with("embeddings/")
        || normalized == "systemone"
        || normalized.starts_with("systemone/")
    {
        return true;
    }

    if method.eq_ignore_ascii_case("GET") || method.eq_ignore_ascii_case("HEAD") {
        if normalized == "models" || normalized.starts_with("models/") {
            return true;
        }
    }

    false
}

fn existing_session_header(headers: &[Header]) -> Option<String> {
    headers
        .iter()
        .filter(|header| header.name.eq_ignore_ascii_case("x-opencode-session"))
        .filter_map(|header| {
            let trimmed = header.value.trim();
            if trimmed.is_empty() {
                None
            } else {
                Some(trimmed.chars().take(MAX_SESSION_HEADER).collect())
            }
        })
        .next()
}

fn body_as_json(body: &Option<Body>) -> Option<Value> {
    let body = body.as_ref()?;
    if !matches!(body.encoding, BodyEncoding::Utf8) || body.data.is_empty() {
        return None;
    }
    serde_json::from_str(&body.data).ok()
}

fn response_id_from_buffered_body(body: &Option<Body>) -> Option<String> {
    let value = body_as_json(body)?;
    let mut stack = vec![&value];
    while let Some(current) = stack.pop() {
        match current {
            Value::Object(object) => {
                if let Some(id) = object.get("response").and_then(Value::as_object) {
                    if let Some(value) = id.get("id").and_then(Value::as_str) {
                        if value.starts_with("resp_") {
                            return Some(value.to_string());
                        }
                    }
                }
                if let Some(value) = object.get("id").and_then(Value::as_str) {
                    if value.starts_with("resp_") {
                        return Some(value.to_string());
                    }
                }
                for child in object.values() {
                    stack.push(child);
                }
            }
            Value::Array(items) => {
                for child in items {
                    stack.push(child);
                }
            }
            _ => {}
        }
    }
    None
}

fn empty_annotations() -> Annotations {
    Annotations {
        session_id: None,
        session_source: None,
        session_injected: None,
        body_modified: None,
    }
}

fn unchanged() -> Outcome {
    Outcome {
        change: None,
        annotations: empty_annotations(),
    }
}

fn log(level: Level, message: &str) {
    host::log(level, message);
}

impl Guest for Component {
    fn transform(context: RequestContext, message: HttpMessage) -> Result<Outcome, String> {
        match context.hook {
            Hook::OutgoingRequest => handle_outgoing(context, message),
            Hook::IncomingResponse => handle_incoming_response(context, message),
            Hook::IncomingResponseChunk => handle_incoming_chunk(context, message),
            Hook::IncomingResponseEnd => handle_incoming_end(context),
        }
    }

    fn flush(context: RequestContext) -> Result<Outcome, String> {
        let request_id = context.request_id.clone();
        let mut guard = state().lock().map_err(|_| "plugin state lock failed".to_string())?;

        let mut response_id = None;
        if let Some(request) = guard.requests.get_mut(&request_id) {
            request.sse.finish_response_id(&mut response_id);
        }

        let session_id = guard
            .requests
            .get(&request_id)
            .and_then(|request| request.session_id.clone());
        if let (Some(id), Some(session)) = (response_id, session_id) {
            guard.set_affinity(id, session);
        }

        if guard.requests.remove(&request_id).is_some() {
            log(
                Level::Debug,
                &format!("completed response session tracking for request {request_id}"),
            );
        }

        Ok(unchanged())
    }
}

fn handle_outgoing(context: RequestContext, message: HttpMessage) -> Result<Outcome, String> {
    let path = context.path.clone();
    let method = context.method.clone();
    if is_exempt(&method, &path) {
        return Ok(unchanged());
    }

    let request_id = context.request_id.clone();

    let mut updated_headers = message.headers.clone();
    let existing = existing_session_header(&updated_headers);
    let (session_id, source, injected) = if let Some(existing) = existing {
        // A client-supplied session is preserved, but its Responses API affinity is still tracked.
        if let Ok(mut guard) = state().lock() {
            guard.requests.insert(
                request_id.clone(),
                SessionState {
                    session_id: Some(existing.clone()),
                    sse: SseParser::new(),
                },
            );
        }
        (existing, "preserved", false)
    } else {
        let mut guard = state().lock().map_err(|_| "plugin state lock failed".to_string())?;
        let json = body_as_json(&message.body);
        let (derived, source) = match json.as_ref().and_then(Value::as_object) {
            Some(root) => derive_session(root, &guard),
            None => (random_session_id(), "generated"),
        };
        guard.requests.insert(
            request_id.clone(),
            SessionState {
                session_id: Some(derived.clone()),
                sse: SseParser::new(),
            },
        );
        drop(guard);
        log(
            Level::Debug,
            &format!("injected session header for {method} /v1/{} ({source})", path.trim_matches('/')),
        );
        (derived, source, true)
    };

    if let Some(existing) = updated_headers.iter_mut().find(|header| {
        header.name.eq_ignore_ascii_case("x-opencode-session")
            && !header.value.trim().is_empty()
    }) {
        existing.value = session_id.clone();
    } else {
        updated_headers.retain(|header| !header.name.eq_ignore_ascii_case("x-opencode-session"));
        updated_headers.push(Header {
            name: "x-opencode-session".to_string(),
            value: session_id.clone(),
        });
    }

    Ok(Outcome {
        change: Some(HttpMessageChange {
            status: None,
            headers: Some(updated_headers),
            body: None,
        }),
        annotations: Annotations {
            session_id: Some(session_id),
            session_source: Some(source.to_string()),
            session_injected: Some(injected),
            body_modified: None,
        },
    })
}

fn handle_incoming_response(
    context: RequestContext,
    message: HttpMessage,
) -> Result<Outcome, String> {
    let request_id = context.request_id.clone();
    let mut guard = state().lock().map_err(|_| "plugin state lock failed".to_string())?;

    // Buffered responses carry their complete body here. SSE responses have no body yet.
    let response_id = response_id_from_buffered_body(&message.body);
    let Some(request) = guard.requests.get(&request_id) else {
        return Ok(unchanged());
    };
    let session_id = request.session_id.clone();

    if let Some(id) = response_id {
        if let Some(session_id) = session_id {
            guard.set_affinity(id, session_id);
        }
        log(
            Level::Debug,
            &format!("recorded response affinity for request {request_id}"),
        );
    }

    Ok(unchanged())
}

fn handle_incoming_chunk(context: RequestContext, message: HttpMessage) -> Result<Outcome, String> {
    let request_id = context.request_id;
    let Some(body) = message.body else {
        return Ok(unchanged());
    };
    if !matches!(body.encoding, BodyEncoding::Utf8) || body.data.is_empty() {
        return Ok(unchanged());
    }

    let mut guard = state().lock().map_err(|_| "plugin state lock failed".to_string())?;
    let Some(request) = guard.requests.get_mut(&request_id) else {
        return Ok(unchanged());
    };
    let mut found = None;
    request
        .sse
        .feed_response_id(body.data.as_bytes(), &mut found);
    if let (Some(id), Some(session)) = (found, request.session_id.clone()) {
        guard.set_affinity(id, session);
    }

    Ok(unchanged())
}

fn handle_incoming_end(context: RequestContext) -> Result<Outcome, String> {
    let request_id = context.request_id;
    let mut guard = state().lock().map_err(|_| "plugin state lock failed".to_string())?;
    let mut found = None;
    if let Some(request) = guard.requests.get_mut(&request_id) {
        request.sse.finish_response_id(&mut found);
    }
    let session_id = guard
        .requests
        .get(&request_id)
        .and_then(|request| request.session_id.clone());
    if let (Some(id), Some(session)) = (found, session_id) {
        guard.set_affinity(id, session);
    }
    guard.requests.remove(&request_id);
    Ok(unchanged())
}

export!(Component);
