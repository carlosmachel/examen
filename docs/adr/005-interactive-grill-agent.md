# ADR-005: `IGrillAgent` & `factory grill` — Entrada HITL 1 na Fábrica com ACI Somente Leitura

- **Status:** Aceita
- **Data:** 2026-12-01
- **Relacionadas:** ADR-001 (Fluxo com 2 Portões Humanos), ADR-003 (ACI Mínima), ADR-004 (`Factory.Cli` & Control Plane vs Data Plane)

## Contexto
Até a ADR-004, a `SoftwareFactory` implementava a aprovação da Spec (`approve-spec`), o loop autônomo (`run`) e o aceite com evidência (`accept`), mas assumia que o processo de *Grill* (entrevista estruturada para eliminar ambiguidades antes do código e produzir `spec.md` + `adr.md`) ocorria fora do aplicativo. Para fechar o ciclo completo da ADR-001 dentro da própria fábrica — e inaugurar o `Repo2Mermaid` (Marco 3) 100% pela porta da frente — introduzimos o `IGrillAgent` e o comando `factory grill`.

## Decisões

### 1. Princípio do Menor Privilégio Extremo: `GrillAgent` 100% Read-Only
- O `NativeGrillAgent` (em `Factory.Agents`) recebe **exclusivamente 2 ferramentas somente leitura** da ACI (`list_files` e `read_file`), confinadas em `--workspace` via `IWorkspacePathGuard` e bloqueando `.git/`, `bin/` e `obj/`.
- Ele **nunca** recebe `write_file`, `edit_file` ou shell — sendo fisicamente incapaz de alterar qualquer arquivo do repositório mesmo diante de *prompt injection* em arquivos inspecionados.
- Quando a entrevista converge, o agente devolve um **contrato estruturado de domínio** (`GrillDraft`: `SpecMarkdown`, `AdrMarkdown`, `Summary`). É a **casca determinística** (`Factory.Cli`) que valida os caminhos via `SafePathGuard` e grava os artefatos em disco.

### 2. Porta `IGrillAgent` em `Factory.Core` e Loop Multi-Turno Controlado
- `Factory.Core` permanece sem dependência de `Microsoft.Agents.AI` ou `Microsoft.Extensions.AI`, expondo:
  - `IGrillAgent` (`RunTurnAsync(GrillSessionRequest, CancellationToken)`)
  - `GrillSessionRequest` (`WorkItemId`, `Title`, `InitialIdea`, `History`, `RoundNumber`, `MaxRounds`, `ForceFinalize`)
  - `GrillExchange` (`RoundNumber`, `Questions`, `HumanAnswer`)
  - `GrillTurnResult` (`Status`: `NeedsMoreInfo` | `ReadyToDraft` | `TimedOut` | `Cancelled` | `Failed`, `Questions`, `Draft`, `IterationsUsed`, `TokenUsage`, `ErrorMessage`)
  - `GrillDraft` (`SpecMarkdown`, `AdrMarkdown`, `Summary`)
- Contenção probabilística preservada: `MaximumIterationsPerRequest`, timeout via `CancellationToken`, teto de rodadas de entrevista (`--max-rounds`, default `5`) e validação estrita do payload estruturado retornado pelo modelo.
- Suporte a `StubGrillAgent` via `--stub` para execução offline e testes determinísticos.

### 3. Protocolo Interativo `factory grill` e Destino dos Artefatos
- Subcomando em `Factory.Cli`:
  `grill --workspace <dir> --state-dir <dir> --id <id> --title <title> --idea <text> [--spec <rel>] [--adr <rel>] [--target <stack:relDir[:label]>]... [--max-rounds <n>] [--max-attempts <n>] [--actor <name>] [--force] [--stub]`
- Respeita `ControlDataPlaneGuard` (`--state-dir` fisicamente separado de `--workspace`) e rejeita `--id` duplicado (`CliExitCodes.DomainStateError`).
- Durante o loop interativo (`TextReader stdin` / `TextWriter stdout` injetáveis para testes xUnit):
  - Quando `NeedsMoreInfo`: exibe as perguntas numeradas e aguarda a resposta do humano.
  - `/cancel`: encerra sem gravar arquivos nem criar estado no Control Plane.
  - `/done` (ou atingir `MaxRounds`): solicita finalização (`ForceFinalize = true`) para consolidar o `GrillDraft`.
- Quando `ReadyToDraft`:
  - Grava `spec.md` (padrão `docs/specs/<safe-id>.md`) e `adr.md` (padrão `docs/adr/<safe-id>.md`) no `--workspace` validados por `SafePathGuard` (recusando sobrescrever arquivos existentes sem `--force`), para que fiquem versionados no repo alvo e legíveis pelo `NativeLlmCodingAgent`.
  - Persiste `WorkItemContext` no `--state-dir` já submetido em `AwaitingSpecApproval` (**HITL 1**), pronto para revisão humana seguida de `approve-spec -> run -> accept`.

## Consequências
- **Positivas:** Fecha o ciclo ponta a ponta da ADR-001 dentro da própria CLI (`grill -> approve-spec -> run -> accept`), demonstra na prática 2 agentes com superfícies de privilégio distintas (`GrillAgent` read-only vs `CodingAgent` read-write) e mantém 100% de testabilidade offline.
- **Trade-offs:** Adiciona 1 passo de parsing/validação de resposta estruturada do LLM no `NativeGrillAgent` (exigindo tratamento claro de respostas malformadas) e grava os documentos aprovados no `--workspace` antes do `approve-spec` (mitigado por `--force` explícito e `/cancel` limpo).
