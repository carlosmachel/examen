# ADR-008: Registro Multi-Provedor de LLMs (`LlmChatClientRegistry`) e Roteamento por Papel

- **Status:** Aceita
- **Data:** 2026-12-06
- **Relacionadas:** ADR-001 (Separação por Eixo de Mudança), ADR-003 (`NativeLlmCodingAgent`), ADR-004 (`Factory.Cli` Composition Root), ADR-005 (`IGrillAgent`), ADR-007 (Responses API)

## Contexto
Embora `NativeGrillAgent` e `NativeLlmCodingAgent` já dependam exclusivamente da abstração `IChatClient` (`Microsoft.Extensions.AI`), `Factory.Cli` e `Factory.Agents/Providers` ainda estavam acoplados diretamente a `AzureOpenAiOptions` e `AzureOpenAiChatClientFactory`. Com múltiplos papéis de agente (`Grill`, `Coding` e o futuro `Review` da ADR-009) e a necessidade real de alternar provedores e modelos (ex.: Azure OpenAI para `Coding`, OpenAI direto para `Review` ou servidor local compatível com OpenAI como Ollama/LM Studio para testes de baixo custo), manter a CLI acoplada a um único provedor viola a separação por eixo de mudança da ADR-001.

## Decisões

### 1. Papéis de Agente e Contrato Agnóstico de Configuração em `Factory.Agents/Providers`
- Introduzir em `Factory.Agents.Providers` (sem alterar `Factory.Core` nem `Factory.Orchestrator`, e **sem adicionar nenhum pacote NuGet**):
  - `FactoryAgentRole` (`Default`, `Grill`, `Coding`, `Review`).
  - `LlmApiMode` (`ChatCompletions`, `Responses`).
  - `LlmConfigurationException : InvalidOperationException` como exceção pública de configuração acionável.
  - `LlmProviderOptions` (`Provider`, `Model`, `Endpoint`, `ApiKey`, `ApiMode`, `Role`) com `ToString()`/`PrintMembers` redigindo `ApiKey` (`[REDACTED]`) para nunca vazar segredos em logs ou diagnósticos.

### 2. Precedência Determinística e Isolamento de Credenciais por Papel
- `LlmProviderOptions.FromEnvironment(role)` resolve variáveis de ambiente seguindo precedência estrita:
  1. Override por papel: `FACTORY_GRILL_LLM_*`, `FACTORY_CODING_LLM_*`, `FACTORY_REVIEW_LLM_*`.
  2. Configuração genérica: `FACTORY_LLM_PROVIDER`, `FACTORY_LLM_ENDPOINT`, `FACTORY_LLM_MODEL`, `FACTORY_LLM_API_KEY`, `FACTORY_LLM_API_MODE`.
  3. Retrocompatibilidade legada: `AZURE_OPENAI_*` (quando provedor efetivo é `azure-openai` ou inferido automaticamente) e `OPENAI_*` (quando provedor efetivo é `openai` ou inferido via `OPENAI_API_KEY`).
- **Isolamento crítico entre provedores:** quando um papel declara `FACTORY_<ROLE>_LLM_PROVIDER` diferente do provedor padrão efetivo (ex.: padrão `azure-openai`, mas `FACTORY_REVIEW_LLM_PROVIDER=openai`), os campos `ENDPOINT`, `MODEL`, `API_KEY` e `API_MODE` **não herdam** os valores genéricos `FACTORY_LLM_*` nem `AZURE_OPENAI_*` do outro provedor — evitando vazamento acidental de chaves ou endpoints entre provedores. Quando o papel mantém o mesmo provedor (ex.: sobrescrevendo apenas `FACTORY_CODING_LLM_MODEL`), herda normalmente os demais campos do padrão.

### 3. Registro Plugável (`ILlmChatClientProvider` + `LlmChatClientRegistry`) com 3 Provedores Built-In
- `ILlmChatClientProvider` (`ProviderId`, `Create(LlmProviderOptions)`) e `ILlmChatClientFactory` implementada por `LlmChatClientRegistry` (lookup case-insensitive e construtor aberto para provedores futuros como Anthropic/Gemini ou fakes de teste).
- Três provedores built-in usando exclusivamente os pacotes já presentes em `Factory.Agents.csproj`:
  1. **`azure-openai`** (`AzureOpenAiChatClientProvider`): delega para `AzureOpenAiOptions` + `AzureOpenAiChatClientFactory` preservando fail-fast de endpoint (`/openai/...`, `/api/projects/...`), `DefaultAzureCredential`/`ApiKeyCredential` e modos `chat`/`responses`.
  2. **`openai`** (`OpenAiChatClientProvider`): exige `ApiKey` e `Model`, suporta `Endpoint` opcional e modos `ChatCompletions` (`OpenAIClient`) e `Responses` (`ResponsesClient`).
  3. **`openai-compatible`** (`OpenAiCompatibleChatClientProvider`): exige `Endpoint` e `Model`, usa credencial placeholder `"not-required"` quando `ApiKey` é omitida (compatível com Ollama / LM Studio locais), suportando `ChatCompletions` e `Responses`.

### 4. Desacoplamento Total de `Factory.Cli`
- `FactoryCliApp` deixa de conhecer `AzureOpenAiOptions` e passa a depender exclusivamente de `Func<LlmProviderOptions, IChatClient>` (default `LlmChatClientRegistry.CreateDefault().Create`) e `LlmConfigurationException` -> `CliExitCodes.ConfigurationError`.
- `grill` e `revise-spec` resolvem `FactoryAgentRole.Grill`; `run` resolve `FactoryAgentRole.Coding`.
- Retrocompatibilidade 100% preservada com configurações existentes baseadas apenas em `AZURE_OPENAI_*`.

## Consequências
- **Positivas:** Permite roteamento de modelo/provedor por papel (ex.: modelo mais barato no `Grill`, mais forte no `Coding` e provedor independente no futuro `Review`), suporta provedores locais compatíveis com OpenAI sem novos pacotes NuGet e desacopla `Factory.Cli` de qualquer provedor específico.
- **Trade-offs:** Configuração via variáveis de ambiente (12-Factor) pode crescer se houver muitos papéis (perfis em arquivo JSON/YAML podem ser introduzidos posteriormente sem alterar `LlmProviderOptions` nem `LlmChatClientRegistry`); `Factory.Core` e `Factory.Orchestrator` permanecem intactos.
