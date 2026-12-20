use aiproviderrouter::plugins::types::Header;
use exports::aiproviderrouter::plugins::provider::{Guest, ProviderPreset};

wit_bindgen::generate!({
    path: "../../wit",
    world: "provider-plugin",
});

struct Component;

impl Guest for Component {
    fn presets() -> Result<Vec<ProviderPreset>, String> {
        Ok(vec![ProviderPreset {
            key: "anthropic".to_string(),
            name: "Anthropic".to_string(),
            base_url: "https://api.anthropic.com/v1".to_string(),
            description: "Anthropic Claude Messages API.".to_string(),
            api_key_header: "x-api-key".to_string(),
            api_key_prefix: String::new(),
            default_headers: vec![Header {
                name: "anthropic-version".to_string(),
                value: "2023-06-01".to_string(),
            }],
        }])
    }
}

export!(Component);
