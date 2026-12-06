# SoftwareFactory

Fábrica de software autoral (*clean room*) em **C# / .NET 10** (`SoftwareFactory.slnx`) orientada por **orquestração determinística (FSM)**, separação estrita de camadas por eixo de mudança e controle humano em **2 checkpoints de aprovação (HITL)** com **teto automático de tentativas (`MaxAttempts = 3`)**.

O domínio (`Factory.Core`) é isolado de I/O, processos de SO, UI de terminal e SDKs de IA — garantia validada automaticamente por `ArchitectureBoundaryTests`.

---

## Arquitetura Real dos Projetos (`.csproj`) — *Dogfooding via `Repo2Mermaid`*

O diagrama abaixo foi gerado automaticamente rodando o **[`Repo2Mermaid`](../repo2mermaid)** (primeiro produto construído ponta a ponta pela própria `SoftwareFactory`) sobre `SoftwareFactory.slnx`:

```mermaid
flowchart LR
Factory_Agents["Factory.Agents"]
Factory_Cli["Factory.Cli"]
Factory_Core["Factory.Core"]
Factory_Infrastructure["Factory.Infrastructure"]
Factory_Orchestrator["Factory.Orchestrator"]
Factory_Tests["Factory.Tests"]
Factory_Agents --> Factory_Core
Factory_Cli --> Factory_Agents
Factory_Cli --> Factory_Core
Factory_Cli --> Factory_Infrastructure
Factory_Cli --> Factory_Orchestrator
Factory_Infrastructure --> Factory_Core
Factory_Orchestrator --> Factory_Agents
Factory_Orchestrator --> Factory_Core
Factory_Orchestrator --> Factory_Infrastructure
Factory_Tests --> Factory_Agents
Factory_Tests --> Factory_Cli
Factory_Tests --> Factory_Core
Factory_Tests --> Factory_Infrastructure
Factory_Tests --> Factory_Orchestrator
```

### Papel de cada projeto
- **`Factory.Core`:** domínio, FSM (`WorkItemContext`, `WorkItemState`), evidência de aceite e portas (`IWorkItemStore`, `IGrillAgent`, `ICodingAgent`, `IBuildVerifier`, `IWorkspacePathGuard`) — **zero dependências externas**.
- **`Factory.Infrastructure`:** persistência atômica (`JsonFileWorkItemStore`), segurança de caminho (`SafePathGuard` com proteção contra *symlink escape*) e verificação determinística via SO (`ProcessBuildVerifier` + `DotNetVerificationAdapter`).
- **`Factory.Agents`:** agentes in-process em `Microsoft.Agents.AI` / `Microsoft.Extensions.AI` (`NativeGrillAgent` estritamente *read-only* com 2 tools; `NativeLlmCodingAgent` confinado a 5 tools sem shell + injeção de Spec/ADR) e provedor Azure AI Foundry / Azure OpenAI (`ChatCompletions` e `Responses API`).
- **`Factory.Orchestrator`:** `WorkflowEngine` determinístico (loop `Implementing -> Verifying`, acumulação de `ModifiedFiles` no `DiffSummary`, teto `MaxAttempts = 3`).
- **`Factory.Cli`:** *Composition Root* único, separação física **Control Plane (`--state-dir`) vs Data Plane (`--workspace`)**, subcomandos 1:1 com a FSM e TUI legível com `Spectre.Console` (spinner vivo em `stderr` + *word-wrap*).

---

## Fluxo Implementado na FSM (`WorkItemContext` + `WorkflowEngine`)

```mermaid
flowchart LR
    Draft["Draft"] -->|"factory grill (Read-Only)"| HITL1["AwaitingSpecApproval (Checkpoint 1)"]
    HITL1 -->|"factory revise-spec"| Draft
    HITL1 -->|"factory reject"| Rejected["Rejected (Terminal)"]

    HITL1 -->|"factory approve-spec"| Impl["Implementing (ICodingAgent)"]

    subgraph AUTO["Loop Autônomo - WorkflowEngine (MaxAttempts = 3)"]
        Impl -->|"BeginVerification()"| Verify["Verifying (IBuildVerifier / SO)"]
        Verify -->|"Falhou (AttemptCount < 3)"| Impl
    end

    Verify -->|"Falhou (3/3)"| Escalated["EscalatedToHuman (Pausa segura)"]
    Escalated -->|"factory resume --guidance"| Impl
    Escalated -->|"factory resume --return-to-spec"| HITL1
    Escalated -->|"factory reject"| Rejected

    Verify -->|"Passou com evidência real"| HITL2["AwaitingAcceptance (Checkpoint 2)"]
    HITL2 -->|"factory accept"| Accepted["Accepted (Terminal)"]
    HITL2 -->|"factory request-changes"| Impl
    HITL2 -->|"factory reject"| Rejected
```

---

## Como Executar

```bash
# Restaurar e compilar a solução (.NET 10, 0 warnings)
dotnet build SoftwareFactory.slnx

# Rodar a suíte completa de testes determinísticos (xUnit + ArchitectureBoundaryTests)
dotnet test SoftwareFactory.slnx --no-build

# Ver todos os subcomandos e variáveis de ambiente da CLI
dotnet run --project src/Factory.Cli -- --help
```

### Variáveis de ambiente (Azure AI Foundry / Azure OpenAI)
- `AZURE_OPENAI_ENDPOINT` — URL base do recurso (ex.: `https://<resource>.openai.azure.com/` ou `https://<resource>.cognitiveservices.azure.com/`, sem `/openai/...`)
- `AZURE_OPENAI_DEPLOYMENT_NAME` — nome exato do deployment
- `AZURE_OPENAI_API_MODE` *(opcional)* — `chat` (padrão) ou `responses` (necessário para modelos de nova geração com *tool calling* + *reasoning*)
- `AZURE_OPENAI_API_KEY` *(opcional; sem chave usa `DefaultAzureCredential`)*

Também há um visualizador interativo passo a passo da FSM em [docs/visual/fsm-visualizer.html](docs/visual/fsm-visualizer.html).

---

## ADRs e Documentação

- [ADR-001: Fluxo com Dois Checkpoints Humanos e Arquitetura em Quatro Projetos (.NET)](docs/adr/001-fluxo-e-arquitetura-base.md)
- [ADR-002: Gate Determinístico de Verificação via Processo de SO e Adaptabilidade Multi-Stack](docs/adr/002-process-build-verifier-multi-stack.md)
- [ADR-003: Primeiro Agente Real (`NativeLlmCodingAgent`), ACI Mínima e Fronteira Multi-Backend](docs/adr/003-native-coding-agent-and-aci.md)
- [ADR-004: `Factory.Cli` Composition Root, Control Plane vs Data Plane e Provedor Azure OpenAI](docs/adr/004-factory-cli-composition-root.md)
- [ADR-005: `IGrillAgent` Read-Only e Comando Interativo `factory grill`](docs/adr/005-interactive-grill-agent.md)
- [ADR-006: Melhorias de Dogfooding — `revise-spec`, `GrillAgent` Ancorado, Progresso e Fail-Fast de Endpoint](docs/adr/006-grill-ux-spec-revision-and-endpoint-validation.md)
- [ADR-007: Hardening Pós-Dogfooding — Fix `resume`, Responses API, `delete_file`, Spec Grounding e TUI `Spectre.Console`](docs/adr/007-dogfooding-hardening-responses-api-and-spectre-tui.md)
