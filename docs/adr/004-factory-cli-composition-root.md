# ADR-004: `Factory.Cli` — Composition Root, Control Plane vs Data Plane e Provedor Real de `IChatClient`

- **Status:** Aceita
- **Data:** 2026-12-01
- **Relacionadas:** ADR-001 (Fluxo e Topologia Base), ADR-002 (Gate Determinístico via SO & Multi-Stack), ADR-003 (Primeiro Agente Real & ACI Mínima)

## Contexto
Com os Marcos 0, 1 e 2 concluídos, a `SoftwareFactory` possui os 4 projetos de biblioteca isolados (`Factory.Core`, `Factory.Infrastructure`, `Factory.Agents`, `Factory.Orchestrator`) validados por 62 testes determinísticos. Para executar a fábrica de ponta a ponta sobre o primeiro repositório alvo externo (`Repo2Mermaid`, Marco 3), precisamos de um executável que atue como **Composition Root**, exponha os **2 pontos humanos (HITL 1 e HITL 2)** via linha de comando e conecte um provedor real de `IChatClient` sem violar o isolamento entre bibliotecas.

## Decisões

### 1. `src/Factory.Cli` como Composition Root
- Criamos `src/Factory.Cli` (projeto console .NET 10 adicionado à `SoftwareFactory.slnx`).
- `Factory.Cli` é o **único projeto de produção** autorizado a referenciar `Factory.Core`, `Factory.Infrastructure`, `Factory.Agents` e `Factory.Orchestrator`.
- Os `ArchitectureBoundaryTests` continuam blindando os 4 projetos de biblioteca (especialmente: `Factory.Core` sem SDKs de IA/IO; `Factory.Infrastructure` e `Factory.Agents` nunca se referenciam).

### 2. Separação Física: Control Plane (`--state-dir`) vs Data Plane (`--workspace`)
- **Data Plane (`--workspace`):** diretório do repositório alvo que o agente de código inspeciona/edita via `SafePathGuard` e onde o `ProcessBuildVerifier` executa `dotnet build` / `dotnet test`.
- **Control Plane (`--state-dir`):** diretório onde a fábrica persiste `WorkItemContext.json` (`JsonFileWorkItemStore`) e os arquivos de log do `ProcessBuildVerifier` (`<state-dir>/logs`).
- **Invariante de segurança:** `Factory.Cli` **rejeita** `--state-dir` igual ou contido dentro de `--workspace` (e vice-versa). Assim, nenhum agente (Classe A in-process ou Classe B externo futuro) consegue alcançar fisicamente o estado da máquina ou as evidências de auditoria, e o repositório alvo permanece limpo no Git.

### 3. Provedor Real de `IChatClient` em `Factory.Agents` (Azure AI Foundry / Azure OpenAI) + Modo `--stub`
- Para respeitar a separação por eixo de mudança (ADR-001), os pacotes de provedor de LLM (`Azure.AI.OpenAI`, `Microsoft.Extensions.AI.OpenAI`, `Azure.Identity`) ficam em **`Factory.Agents`** (ex.: `Factory.Agents/Providers/AzureOpenAiChatClientFactory.cs` + `AzureOpenAiOptions`), e **não** em `Factory.Cli` nem em `Factory.Infrastructure`.
- `Factory.Cli` permanece livre de dependência direta de SDKs de provedores de LLM: apenas lê as variáveis de ambiente, monta `AzureOpenAiOptions` e delega a criação do `IChatClient` (via `.AsIChatClient()`) para `Factory.Agents`.
- Configuração 100% por variáveis de ambiente (zero segredo em disco ou código):
  - `AZURE_OPENAI_ENDPOINT` (obrigatória no modo real)
  - `AZURE_OPENAI_DEPLOYMENT_NAME` (obrigatória no modo real)
  - Autenticação: `DefaultAzureCredential` por padrão; se `AZURE_OPENAI_API_KEY` estiver definida, usa `ApiKeyCredential`.
- Flag `--stub` no comando `run` permite *dry-run* determinístico offline usando `StubCodingAgent` (sem custo de API) para validação operacional e testes end-to-end da CLI.

### 4. Subcomandos Explícitos Mapeados 1:1 à FSM (`WorkItemContext`)
Os comandos espelham diretamente as transições humanas e autônomas da ADR-001:
- `init` — cria o `WorkItemContext`, configura `VerificationTargets` (ex.: `--target dotnet:.`) e submete Spec + ADR para aprovação (`SubmitForSpecApproval` -> `AwaitingSpecApproval`, HITL 1).
- `approve-spec` — aprova Spec/ADR (`ApproveSpec` -> `Implementing`).
- `run` — instancia o `WorkflowEngine` (com `NativeLlmCodingAgent` real ou `--stub`) + `ProcessBuildVerifier` e executa `RunAutonomousLoopAsync` até `AwaitingAcceptance` ou `EscalatedToHuman`.
- `status` — imprime estado atual, `AttemptCount`/`MaxAttempts`, `LastFailureReason`, targets e `AcceptanceEvidence` (incluindo caminho do log de verificação).
- `accept` — aprova a entrega baseada na evidência (`Accept` -> `Accepted`, HITL 2).
- `request-changes` — solicita ajustes a partir de `AwaitingAcceptance` (`RequestChanges` -> `Implementing`).
- `resume` — retoma de `EscalatedToHuman` com orientação humana (`ResumeFromEscalation`).
- `reject` — rejeita o item em qualquer ponto humano (`Reject` -> `Rejected`).

## Consequências
- **Positivas:** Execução real ponta a ponta contra repositórios externos sem poluir `Factory.Core` nem misturar estado da fábrica com código do projeto alvo; testabilidade offline preservada via `--stub` e testes da CLI.
- **Trade-offs:** Exige informar/configurar `--state-dir` fora do `--workspace` (mitigado por default seguro fora do workspace quando omitido ou validação explícita clara); início focado em Azure OpenAI/Foundry, mantendo `IChatClient` aberto para outros provedores depois.
