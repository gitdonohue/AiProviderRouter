use std::collections::HashMap;
use std::sync::{Mutex, OnceLock};

wit_bindgen::generate!({
    path: "../../../../wit",
    world: "plugin",
});

use aiproviderrouter::plugins::host;
use aiproviderrouter::plugins::types::{
    Annotations, Body, BodyEncoding, Header, Hook, HttpMessageChange, Level,
};
use exports::aiproviderrouter::plugins::transform::{
    Guest, HttpMessage, Outcome, RequestContext,
};

#[derive(Default, Clone)]
struct Stored {
    response_header: Option<Header>,
    request_control: HashMap<String, String>,
}

fn state() -> &'static Mutex<HashMap<String, Stored>> {
    static STATE: OnceLock<Mutex<HashMap<String, Stored>>> = OnceLock::new();
    STATE.get_or_init(|| Mutex::new(HashMap::new()))
}

fn get_header(headers: &[Header], name: &str) -> Option<String> {
    headers
        .iter()
        .find(|header| header.name.eq_ignore_ascii_case(name) && !header.value.trim().is_empty())
        .map(|header| header.value.trim().to_string())
}

fn parse_header_line(line: &str) -> Option<Header> {
    let (name, value) = line.split_once(':')?;
    let name = name.trim();
    if name.is_empty() {
        return None;
    }
    Some(Header {
        name: name.to_string(),
        value: value.trim().to_string(),
    })
}

fn set_header(headers: &mut Vec<Header>, header: Header) {
    headers.retain(|existing| !existing.name.eq_ignore_ascii_case(&header.name));
    headers.push(header);
}

fn unchanged() -> Outcome {
    Outcome {
        change: None,
        annotations: Annotations {
            session_id: None,
            session_source: None,
            session_injected: None,
            body_modified: None,
        },
    }
}

struct Component;

impl Guest for Component {
    fn transform(context: RequestContext, message: HttpMessage) -> Result<Outcome, String> {
        match context.hook {
            Hook::OutgoingRequest => handle_outgoing(context, message),
            Hook::IncomingResponse => handle_incoming_response(context, message),
            Hook::IncomingResponseChunk => handle_incoming_chunk(context, message),
            Hook::IncomingResponseEnd => Ok(unchanged()),
        }
    }

    fn flush(context: RequestContext) -> Result<Outcome, String> {
        let mut guard = state().lock().map_err(|_| "state lock".to_string())?;
        let stored = guard.remove(&context.request_id);
        let Some(stored) = stored else {
            return Ok(unchanged());
        };

        let flush = stored.request_control.get("flush").cloned();
        if let Some(bytes) = flush {
            return Ok(Outcome {
                change: Some(HttpMessageChange {
                    status: None,
                    headers: None,
                    body: Some(Body {
                        encoding: BodyEncoding::Utf8,
                        data: bytes,
                    }),
                }),
                annotations: Annotations {
                    session_id: None,
                    session_source: None,
                    session_injected: None,
                    body_modified: Some(true),
                },
            });
        }

        Ok(unchanged())
    }
}

fn handle_outgoing(context: RequestContext, message: HttpMessage) -> Result<Outcome, String> {
    host::log(
        Level::Info,
        &format!(
            "outgoing provider={} path={} request={}",
            context.provider_id, context.path, context.request_id
        ),
    );

    if let Some(mode) = get_header(&message.headers, "x-test-mode") {
        match mode.as_str() {
            "loop" => loop {
                std::hint::spin_loop();
            },
            "trap" => panic!("test trap requested"),
            "error" => return Err("test plugin rejected the request".to_string()),
            "memory" => {
                let mut buffer: Vec<u8> = Vec::new();
                loop {
                    buffer.resize(buffer.len() + 65536, 7);
                    std::hint::black_box(&buffer);
                }
            }
            "invalid-output" => {
                let mut headers = message.headers.clone();
                headers.push(Header {
                    name: "x-test-invalid".to_string(),
                    value: "line1\r\nline2".to_string(),
                });
                return Ok(Outcome {
                    change: Some(HttpMessageChange {
                        status: None,
                        headers: Some(headers),
                        body: None,
                    }),
                    annotations: Annotations {
                        session_id: None,
                        session_source: None,
                        session_injected: None,
                        body_modified: None,
                    },
                });
            }
            "invalid-status" => {
                return Ok(Outcome {
                    change: Some(HttpMessageChange {
                        status: Some(999),
                        headers: None,
                        body: None,
                    }),
                    annotations: Annotations {
                        session_id: None,
                        session_source: None,
                        session_injected: None,
                        body_modified: None,
                    },
                });
            }
            _ => {}
        }
    }

    if let Some(count) = get_header(&message.headers, "x-test-log").and_then(|v| v.parse::<u32>().ok()) {
        for i in 0..count {
            host::log(Level::Debug, &format!("test log {i}"));
        }
    }

    let mut stored = Stored::default();
    if let Some(line) = get_header(&message.headers, "x-test-set-response-header") {
        stored.response_header = parse_header_line(&line);
    }

    if let Some(value) = get_header(&message.headers, "x-test-response-body") {
        stored.request_control.insert("response_body".to_string(), value);
    }
    if let Some(value) = get_header(&message.headers, "x-test-uppercase") {
        stored.request_control.insert("uppercase".to_string(), value);
    }
    if let Some(value) = get_header(&message.headers, "x-test-flush") {
        stored.request_control.insert("flush".to_string(), value);
    }
    if let Some(value) = get_header(&message.headers, "x-test-see-request-header") {
        if let Some(seen) = get_header(&message.headers, &value) {
            stored.request_control.insert("seen_request_header".to_string(), seen);
        }
    }

    {
        let mut guard = state().lock().map_err(|_| "state lock".to_string())?;
        guard.insert(context.request_id.clone(), stored);
    }

    let mut headers = message
        .headers
        .iter()
        .filter(|header| {
            let name = header.name.to_ascii_lowercase();
            name != "x-test-mode"
                && name != "x-test-log"
                && name != "x-test-set-request-header"
                && name != "x-test-request-body"
                && name != "x-test-set-response-header"
                && name != "x-test-response-body"
                && name != "x-test-uppercase"
                && name != "x-test-flush"
                && name != "x-test-see-request-header"
        })
        .cloned()
        .collect::<Vec<_>>();

    if let Some(line) = get_header(&message.headers, "x-test-set-request-header") {
        if let Some(header) = parse_header_line(&line) {
            set_header(&mut headers, header);
        }
    }

    if let Some(seen_name) = get_header(&message.headers, "x-test-see-request-header") {
        let seen = get_header(&message.headers, &seen_name).unwrap_or_else(|| "<absent>".to_string());
        set_header(
            &mut headers,
            Header {
                name: "x-test-seen-request-header".to_string(),
                value: seen,
            },
        );
    }

    if get_header(&message.headers, "x-test-copy-auth").is_some() {
        let seen = get_header(&message.headers, "authorization").unwrap_or_else(|| "<absent>".to_string());
        set_header(
            &mut headers,
            Header {
                name: "x-test-saw-auth".to_string(),
                value: seen,
            },
        );
    }

    let body = if let Some(body) = get_header(&message.headers, "x-test-request-body") {
        Some(Body {
            encoding: BodyEncoding::Utf8,
            data: body,
        })
    } else {
        message.body
    };

    let changed = get_header(&message.headers, "x-test-set-request-header").is_some()
        || get_header(&message.headers, "x-test-request-body").is_some()
        || get_header(&message.headers, "x-test-copy-auth").is_some()
        || get_header(&message.headers, "x-test-see-request-header").is_some()
        || headers.len() != message.headers.len();

    Ok(Outcome {
        change: changed.then_some(HttpMessageChange {
            status: None,
            headers: Some(headers),
            body,
        }),
        annotations: Annotations {
            session_id: None,
            session_source: None,
            session_injected: None,
            body_modified: None,
        },
    })
}

fn handle_incoming_response(context: RequestContext, message: HttpMessage) -> Result<Outcome, String> {
    host::log(
        Level::Info,
        &format!("incoming status={} request={}", message.status.unwrap_or(0), context.request_id),
    );

    let guard = state().lock().map_err(|_| "state lock".to_string())?;
    let Some(stored) = guard.get(&context.request_id).cloned() else {
        return Ok(unchanged());
    };
    drop(guard);

    let mut headers = message.headers.clone();
    if let Some(header) = stored.response_header {
        set_header(&mut headers, header);
    }

    let body = if let Some(replacement) = stored.request_control.get("response_body") {
        Some(Body {
            encoding: BodyEncoding::Utf8,
            data: replacement.clone(),
        })
    } else {
        None
    };

    let changed = headers.len() != message.headers.len() || body.is_some();
    let body_modified = body.is_some();
    Ok(Outcome {
        change: changed.then_some(HttpMessageChange {
            status: None,
            headers: Some(headers),
            body,
        }),
        annotations: Annotations {
            session_id: None,
            session_source: None,
            session_injected: None,
            body_modified: body_modified.then_some(true),
        },
    })
}

fn handle_incoming_chunk(context: RequestContext, message: HttpMessage) -> Result<Outcome, String> {
    let guard = state().lock().map_err(|_| "state lock".to_string())?;
    let Some(stored) = guard.get(&context.request_id) else {
        return Ok(unchanged());
    };
    let uppercase = stored.request_control.contains_key("uppercase");
    drop(guard);

    if !uppercase {
        return Ok(unchanged());
    }

    let Some(body) = message.body else {
        return Ok(unchanged());
    };
    if !matches!(body.encoding, BodyEncoding::Utf8) {
        return Ok(unchanged());
    }

    let transformed: String = body.data.chars().flat_map(|c| c.to_uppercase()).collect();
    Ok(Outcome {
        change: Some(HttpMessageChange {
            status: None,
            headers: None,
            body: Some(Body {
                encoding: BodyEncoding::Utf8,
                data: transformed,
            }),
        }),
        annotations: Annotations {
            session_id: None,
            session_source: None,
            session_injected: None,
            body_modified: Some(true),
        },
    })
}

export!(Component);
