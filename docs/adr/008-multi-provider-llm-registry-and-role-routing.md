# ADR-008: Multi-Provider LLM Registry (`LlmChatClientRegistry`) and Per-Role Routing

- **Status:** Accepted
- **Date:** 2026-12-06
- **Related:** ADR-001 (Separation by Axis of Change), ADR-003 (`NativeLlmCodingAgent`), ADR-004 (`Factory.Cli` Composition Root), ADR-005 (`IGrillAgent`), ADR-007 (Responses API)

## Context

Although `NativeGrillAgent` and `NativeLlmCodingAgent` already depend exclusively on the `IChatClient` abstraction (`Microsoft.Extensions.AI`), `Factory.Cli` and `Factory.Agents/Providers` were still directly coupled to `AzureOpenAiOptions` and `AzureOpenAiChatClientFactory`. With multiple agent roles (`Grill`, `Coding` and the future `Review` of ADR-009) and the real need to switch providers and models (e.g. Azure OpenAI for `Coding`, OpenAI directly for `Review`, or a local OpenAI-compatible server such as Ollama/LM Studio for low-cost tests), keeping the CLI coupled to a single provider violates ADR-001's separation by axis of change.

## Decision

### 1. Agent Roles and Agnostic Configuration Contract in `Factory.Agents/Providers`
- Introduce in `Factory.Agents.Providers` (without changing `Factory.Core` or `Factory.Orchestrator`, and **without adding any NuGet package**):
  - `FactoryAgentRole` (`Default`, `Grill`, `Coding`, `Review`).
  - `LlmApiMode` (`ChatCompletions`, `Responses`).
  - `LlmConfigurationException : InvalidOperationException` as the public actionable configuration exception.
  - `LlmProviderOptions` (`Provider`, `Model`, `Endpoint`, `ApiKey`, `ApiMode`, `Role`) with `ToString()`/`PrintMembers` redacting `ApiKey` (`[REDACTED]`) so secrets never leak into logs or diagnostics.

### 2. Deterministic Precedence and Per-Role Credential Isolation
- `LlmProviderOptions.FromEnvironment(role)` resolves environment variables following strict precedence:
  1. Per-role override: `FACTORY_GRILL_LLM_*`, `FACTORY_CODING_LLM_*`, `FACTORY_REVIEW_LLM_*`.
  2. Generic configuration: `FACTORY_LLM_PROVIDER`, `FACTORY_LLM_ENDPOINT`, `FACTORY_LLM_MODEL`, `FACTORY_LLM_API_KEY`, `FACTORY_LLM_API_MODE`.
  3. Legacy backward compatibility: `AZURE_OPENAI_*` (when the effective provider is `azure-openai` or inferred automatically) and `OPENAI_*` (when the effective provider is `openai` or inferred via `OPENAI_API_KEY`).
- **Critical isolation between providers:** when a role declares a `FACTORY_<ROLE>_LLM_PROVIDER` different from the effective default provider (e.g. default `azure-openai`, but `FACTORY_REVIEW_LLM_PROVIDER=openai`), the `ENDPOINT`, `MODEL`, `API_KEY` and `API_MODE` fields **do not inherit** the generic `FACTORY_LLM_*` values or the other provider's `AZURE_OPENAI_*` — avoiding accidental leakage of keys or endpoints between providers. When the role keeps the same provider (e.g. overriding only `FACTORY_CODING_LLM_MODEL`), it inherits the remaining default fields normally.

### 3. Pluggable Registry (`ILlmChatClientProvider` + `LlmChatClientRegistry`) with 3 Built-In Providers
- `ILlmChatClientProvider` (`ProviderId`, `Create(LlmProviderOptions)`) and `ILlmChatClientFactory` implemented by `LlmChatClientRegistry` (case-insensitive lookup and a constructor open to future providers such as Anthropic/Gemini or test fakes).
- Three built-in providers using exclusively the packages already present in `Factory.Agents.csproj`:
  1. **`azure-openai`** (`AzureOpenAiChatClientProvider`): delegates to `AzureOpenAiOptions` + `AzureOpenAiChatClientFactory`, preserving endpoint fail-fast (`/openai/...`, `/api/projects/...`), `DefaultAzureCredential`/`ApiKeyCredential` and `chat`/`responses` modes.
  2. **`openai`** (`OpenAiChatClientProvider`): requires `ApiKey` and `Model`, supports an optional `Endpoint` and the `ChatCompletions` (`OpenAIClient`) and `Responses` (`ResponsesClient`) modes.
  3. **`openai-compatible`** (`OpenAiCompatibleChatClientProvider`): requires `Endpoint` and `Model`, uses the placeholder credential `"not-required"` when `ApiKey` is omitted (compatible with local Ollama / LM Studio), supporting `ChatCompletions` and `Responses`.

### 4. Full Decoupling of `Factory.Cli`
- `FactoryCliApp` no longer knows `AzureOpenAiOptions` and depends exclusively on `Func<LlmProviderOptions, IChatClient>` (default `LlmChatClientRegistry.CreateDefault().Create`) and `LlmConfigurationException` -> `CliExitCodes.ConfigurationError`.
- `grill` and `revise-spec` resolve `FactoryAgentRole.Grill`; `run` resolves `FactoryAgentRole.Coding`.
- 100% backward compatibility preserved with existing configurations based only on `AZURE_OPENAI_*`.

## Consequences
- **Positive:** Enables per-role model/provider routing (e.g. a cheaper model in `Grill`, a stronger one in `Coding` and an independent provider in the future `Review`), supports local OpenAI-compatible providers without new NuGet packages and decouples `Factory.Cli` from any specific provider.
- **Trade-offs:** Configuration via environment variables (12-Factor) may grow if there are many roles (JSON/YAML file profiles can be introduced later without changing `LlmProviderOptions` or `LlmChatClientRegistry`); `Factory.Core` and `Factory.Orchestrator` remain untouched.

## Verification Criteria

Not recorded at decision time (pre-standard ADR). This section was added during the 2026-12-11 ADR standardization and does not amend the decision; enforcement lives in the existing test suite.
