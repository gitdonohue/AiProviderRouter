use aiproviderrouter::plugins::types::Header;
use exports::aiproviderrouter::plugins::provider::{Guest, ProviderPreset};

wit_bindgen::generate!({
    path: "../../wit",
    world: "provider-plugin",
});

struct Component;

fn bearer_preset(key: &str, name: &str, base_url: &str, description: &str) -> ProviderPreset {
    ProviderPreset {
        key: key.to_string(),
        name: name.to_string(),
        base_url: base_url.to_string(),
        description: description.to_string(),
        api_key_header: "Authorization".to_string(),
        api_key_prefix: "Bearer ".to_string(),
        default_headers: Vec::<Header>::new(),
    }
}

impl Guest for Component {
    fn presets() -> Result<Vec<ProviderPreset>, String> {
        Ok(vec![
            ProviderPreset {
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
            },
            bearer_preset(
                "gemini",
                "Google Gemini",
                "https://generativelanguage.googleapis.com/v1beta/openai",
                "Google Gemini API through its OpenAI-compatible endpoint.",
            ),
            bearer_preset(
                "groq",
                "Groq",
                "https://api.groq.com/openai/v1",
                "Groq's low-latency OpenAI-compatible inference API.",
            ),
            bearer_preset(
                "mistral",
                "Mistral AI",
                "https://api.mistral.ai/v1",
                "Mistral AI's OpenAI-compatible chat completions API.",
            ),
            bearer_preset(
                "deepseek",
                "DeepSeek",
                "https://api.deepseek.com/v1",
                "DeepSeek's OpenAI-compatible API.",
            ),
            bearer_preset(
                "xai",
                "xAI (Grok)",
                "https://api.x.ai/v1",
                "xAI Grok's OpenAI-compatible API.",
            ),
            bearer_preset(
                "together",
                "Together AI",
                "https://api.together.ai/v1",
                "Together AI's serverless open-model inference API.",
            ),
            bearer_preset(
                "fireworks",
                "Fireworks AI",
                "https://api.fireworks.ai/inference/v1",
                "Fireworks AI's OpenAI-compatible inference endpoint.",
            ),
            bearer_preset(
                "perplexity",
                "Perplexity",
                "https://api.perplexity.ai/v1",
                "Perplexity's OpenAI-compatible Agent API.",
            ),
            bearer_preset(
                "cerebras",
                "Cerebras",
                "https://api.cerebras.ai/v1",
                "Cerebras Inference's OpenAI-compatible API.",
            ),
            bearer_preset(
                "cohere",
                "Cohere",
                "https://api.cohere.ai/compatibility/v1",
                "Cohere's OpenAI Compatibility API.",
            ),
            bearer_preset(
                "moonshot",
                "Moonshot AI (Kimi)",
                "https://api.moonshot.ai/v1",
                "Moonshot AI's Kimi OpenAI-compatible API.",
            ),
            bearer_preset(
                "qwen",
                "Alibaba Cloud Qwen (Model Studio)",
                "https://dashscope-intl.aliyuncs.com/compatible-mode/v1",
                "Alibaba Cloud Model Studio's OpenAI-compatible endpoint for Qwen models.",
            ),
        ])
    }
}

export!(Component);
