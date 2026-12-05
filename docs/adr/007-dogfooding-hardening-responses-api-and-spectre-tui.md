# ADR-007: Dogfooding Hardening — `Resume` Guidance, Responses API, `CodingAgent` Ancorado + `delete_file`, `DiffSummary` Real e TUI `Spectre.Console`

- **Status:** Aceita
- **Data:** 2026-12-05
- **Relacionadas:** ADR-001 (Fluxo e Topologia Base), ADR-003 (`NativeLlmCodingAgent` & ACI), ADR-004 (`Factory.Cli` Composition Root), ADR-005 (`IGrillAgent`), ADR-006 (Dogfooding Fixes)

## Contexto
No *dogfooding* real ponta a ponta da `SoftwareFactory` gerando o `Repo2Mermaid` (Marco 3), quatro gargalos concretos apareceram durante execuções reais com modelos de fronteira:

1. **Perda da orientação humana no `resume`:** `WorkItemContext.ResumeFromEscalation(guidance, returnToSpecApproval: false)` zerava `LastFailureReason = null`, impedindo que `WorkflowEngine` entregasse o `--guidance` humano ao `ICodingAgent` em `AgentExecutionRequest.PreviousFailureSummary`.
2. **Incompatibilidade com modelos exclusivos da Responses API:** modelos mais novos no Azure AI Foundry (ex.: `gpt-6-astra`) rejeitam a API legada de Chat Completions e exigem a **Responses API (`/openai/v1/responses`)**.
3. **Agente de código sem contexto real da Spec/ADR nem ferramenta segura de deleção:** `NativeLlmCodingAgent` recebia apenas os caminhos `SpecPath`/`AdrPath` (podendo gerar stubs ou placeholders), não conseguia remover arquivos obsoletos/duplicados (ex.: conflito `MSB1011` entre múltiplos `.csproj`/`.sln`) sem `delete_file`, e `AcceptanceEvidence.DiffSummary` não refletia os arquivos reais modificados pelo agente.
4. **Legibilidade ruim e opacidade no terminal:** perguntas longas quebravam sem *word-wrap* e esperas no LLM não exibiam qual ferramenta o agente estava executando em tempo real.

## Decisões

### 1. Preservação de `--guidance` em `WorkItemContext.ResumeFromEscalation`
- Quando `returnToSpecApproval == false`, `ResumeFromEscalation` grava `LastFailureReason = guidance.Trim()` (alinhado ao comportamento de `RequestChanges`), garantindo que `WorkflowEngine` injete o `--guidance` em `AgentExecutionRequest.PreviousFailureSummary` na tentativa seguinte.
- Quando `returnToSpecApproval == true`, `LastFailureReason` permanece `null`.

### 2. Suporte à Responses API (`/openai/v1/responses`) em `Factory.Agents/Providers`
- Introduzir `AzureOpenAiApiMode` (`ChatCompletions` como padrão retrocompatível, e `Responses`) em `AzureOpenAiOptions`, configurável via variável de ambiente opcional `AZURE_OPENAI_API_MODE` (`chat` | `chat-completions` | `responses`), com erro acionável (`CliExitCodes.ConfigurationError`) para valores inválidos.
- Em `AzureOpenAiChatClientFactory`:
  - `ChatCompletions`: mantém `AzureOpenAIClient.GetChatClient(deployment).AsIChatClient()`.
  - `Responses`: cria `OpenAI.Responses.ResponsesClient` apontando para `<endpoint>/openai/v1/` (suportando `ApiKeyCredential` e `DefaultAzureCredential` via `BearerTokenPolicy` com escopo `https://cognitiveservices.azure.com/.default`) e adapta para `IChatClient` via `.AsIChatClient(deployment)` (isolando `[Experimental("OPENAI001")]` com `#pragma` no escopo mínimo para manter 0 warnings).

### 3. `NativeLlmCodingAgent` Ancorado + `delete_file` Seguro + `IProgress<string>` + `DiffSummary` Real
- **`WorkspaceAciToolkit`:**
  - Adiciona a 5ª ferramenta `delete_file` exclusivamente em `CreateTools()` (para `ICodingAgent`), protegida por `IWorkspacePathGuard` (bloqueando `.git/`, `bin/`, `obj/`, *path traversal*, *symlink escape* e diretórios) e registrando arquivos deletados em `ModifiedFiles`.
  - Mantém `CreateReadOnlyTools()` (usado por `IGrillAgent`) estritamente com 2 ferramentas (`list_files`, `read_file`).
  - Aceita `IProgress<string>?` opcional para emitir status vivos das ferramentas (`Reading ...`, `Editing ...`, `Writing ...`, `Deleting ...`, `Listing ...`).
- **`NativeLlmCodingAgent` e `NativeGrillAgent`:**
  - Aceitam `IProgress<string>?` opcional e reportam início de turnos do modelo e execução de ferramentas.
  - `NativeLlmCodingAgent.BuildPrompt` lê com segurança via `IWorkspacePathGuard` (limitado por `MaxReadBytes`) e injeta diretamente no prompt o conteúdo real de `SpecPath` e `AdrPath` quando presentes no workspace.
  - `NativeCodingAgentOptions.DefaultSystemInstructions` reforça implementação completa da Spec + testes reais (proibindo stubs/placeholders, downgrade de `TargetFramework` ou desabilitação/criação não solicitada de arquivos de solução/projeto) e instrui uso seguro de `delete_file`.
- **`WorkflowEngine`:** acumula `ModifiedFiles` reportados pelo `ICodingAgent` e enriquece `AcceptanceEvidence.DiffSummary` com os arquivos realmente tocados na execução.

### 4. Evolução da ADR-004 — TUI Legível com `Spectre.Console` Estritamente em `Factory.Cli`
- **Evolução explícita da ADR-004:** `Spectre.Console` é permitido **exclusivamente em `Factory.Cli`** como biblioteca de apresentação TUI.
  - Continua estritamente proibido referenciar SDKs de provedores de LLM (`Azure.AI.OpenAI`, `Azure.Identity`, `Microsoft.Extensions.AI.OpenAI`, `OpenAI`) em `Factory.Cli`.
  - Os 4 projetos internos (`Factory.Core`, `Factory.Infrastructure`, `Factory.Agents`, `Factory.Orchestrator`) continuam proibidos de referenciar `Spectre.Console` (validado em `ArchitectureBoundaryTests`).
- Em console interativo real (não redirecionado), `Factory.Cli` usa `Spectre.Console` com *spinner* na mesma linha (`Spinner.Known.Dots`), status vivo via `IProgress<string>` + segundos decorridos em `stderr`, *word-wrap* respeitando a largura do terminal e painéis legíveis para `grill`, `revise-spec`, `run` e `status`.
- Quando executado com `TextWriter` injetado (testes xUnit) ou saída redirecionada, mantém saída plain-text 100% determinística sem códigos ANSI vazando em `stdout`.

## Consequências
- **Positivas:** Escalonamentos humanos passam a guiar efetivamente a retomada do agente; modelos modernos que exigem Responses API funcionam via simples troca de env var; o agente de código trabalha ancorado no conteúdo real da Spec/ADR com capacidade de limpeza segura (`delete_file`) e rastreabilidade real no `DiffSummary`; a experiência no terminal fica clara e profissional sem sacrificar testabilidade determinística.
- **Trade-offs:** Adiciona `Spectre.Console` como dependência de apresentação em `Factory.Cli` e aumenta o tamanho do prompt inicial do `NativeLlmCodingAgent` com o conteúdo de Spec/ADR (mitigado pelo teto configurável `MaxReadBytes`).
