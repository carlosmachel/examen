# SoftwareFactory

Fábrica de software autoral (*clean room*) em **C# / .NET 10** (`SoftwareFactory.slnx`) orientada por **orquestração determinística (FSM)**, separação estrita de camadas por eixo de mudança e controle humano em **2 portões (HITL)** com **teto automático de tentativas (`MaxAttempts = 3`)**.

O domínio (`Factory.Core`) é isolado de I/O, processos de SO e SDKs de IA — garantia validada automaticamente por testes de fronteira arquitetural.

---

## Arquitetura Real dos Projetos (`.csproj`)

O diagrama abaixo reflete exatamente as referências entre projetos, interfaces e classes implementadas hoje no repositório:

```mermaid
flowchart TD
    subgraph ORCH["src/Factory.Orchestrator (Exe)"]
        Program["Program.cs (Composition Root)"]
        Engine["WorkflowEngine"]
        SimVerifier["SimulatedBuildVerifier"]
    end

    subgraph INFRA["src/Factory.Infrastructure (ClassLib)"]
        Store["JsonFileWorkItemStore"]
        Guard["SafePathGuard + PathTraversalException"]
    end

    subgraph AGENTS["src/Factory.Agents (ClassLib)"]
        StubAgent["StubCodingAgent"]
    end

    subgraph CORE["src/Factory.Core (ClassLib - 0 dependencias externas)"]
        subgraph DOMAIN["Domain"]
            Context["WorkItemContext (FSM + MaxAttempts = 3)"]
            State["WorkItemState"]
            Evidence["AcceptanceEvidence"]
            History["StateTransition + WorkItemSnapshot"]
            Ex["InvalidStateTransitionException"]
        end
        subgraph PORTS["Ports"]
            IStore["IWorkItemStore"]
            IAgent["ICodingAgent"]
            IVerifier["IBuildVerifier"]
        end
    end

    subgraph TESTS["tests/Factory.Tests (xUnit)"]
        T1["WorkItemContextFsmTests"]
        T2["SafePathGuardAndPersistenceTests"]
        T3["WorkflowEngineTests"]
        T4["ArchitectureBoundaryTests"]
    end

    Program --> Engine
    Program --> Store
    Program --> StubAgent
    Program --> SimVerifier

    Engine --> Context
    Engine --> IStore
    Engine --> IAgent
    Engine --> IVerifier

    Store -.->|"implements"| IStore
    Store --> Guard
    StubAgent -.->|"implements"| IAgent
    SimVerifier -.->|"implements"| IVerifier

    ORCH --> CORE
    ORCH --> INFRA
    ORCH --> AGENTS
    INFRA --> CORE
    AGENTS --> CORE

    TESTS --> CORE
    TESTS --> INFRA
    TESTS --> AGENTS
    TESTS --> ORCH
```

---

## Fluxo Implementado na FSM (`WorkItemContext` + `WorkflowEngine`)

```mermaid
flowchart LR
    Draft["Draft"] -->|"SubmitForSpecApproval(specPath, adrPath)"| HITL1["AwaitingSpecApproval (HITL 1)"]
    HITL1 -->|"RequestSpecRevision(reason)"| Draft
    HITL1 -->|"Reject(reason)"| Rejected["Rejected (Terminal)"]

    HITL1 -->|"ApproveSpec()"| Impl["Implementing (ICodingAgent)"]

    subgraph AUTO["Loop Autonomo - WorkflowEngine (while CanRunAutonomousStep)"]
        Impl -->|"BeginVerification()"| Verify["Verifying (IBuildVerifier)"]
        Verify -->|"RecordVerificationFailure (AttemptCount < MaxAttempts)"| Impl
    end

    Verify -->|"RecordVerificationFailure (AttemptCount >= 3)"| Escalated["EscalatedToHuman (Teto 3/3)"]
    Escalated -->|"ResumeFromEscalation (AttemptCount = 0)"| Impl
    Escalated -->|"ResumeFromEscalation(returnToSpecApproval: true)"| HITL1
    Escalated -->|"Reject(reason)"| Rejected

    Verify -->|"RecordVerificationSuccess (AcceptanceEvidence completa)"| HITL2["AwaitingAcceptance (HITL 2)"]
    HITL2 -->|"Accept()"| Accepted["Accepted (Terminal)"]
    HITL2 -->|"RequestChanges(feedback) (AttemptCount = 0)"| Impl
    HITL2 -->|"Reject(reason)"| Rejected
```

### Garantias Implementadas no Código Atual
- **Bloqueio do HITL 1:** `WorkflowEngine.RunAutonomousLoopAsync` só executa enquanto `WorkItemContext.CanRunAutonomousStep` é `true` (`Implementing` ou `Verifying`), e `BeginVerification` valida `IsSpecApproved`.
- **Teto automático (`MaxAttempts = 3`):** cada falha (inclusive falha do `ICodingAgent`) chama `RecordVerificationFailure`, incrementa `AttemptCount` e, ao atingir `MaxAttempts`, transita para `EscalatedToHuman`, encerrando o loop e persistindo o estado.
- **Evidência obrigatória no HITL 2:** `RecordVerificationSuccess` exige `AcceptanceEvidence.IsSufficientForAcceptance` (`BuildSucceeded`, `TestsSucceeded`, `DiffSummary` e `ExecutionOutput`).
- **Persistência atômica e proteção de caminho:** `JsonFileWorkItemStore` valida identificadores via `SafePathGuard` (bloqueando *path traversal* e *sibling prefix confusion*) e grava via arquivo `.tmp` + `Flush(flushToDisk: true)` + `File.Move(..., overwrite: true)`.
- **Fronteiras arquiteturais testadas:** `ArchitectureBoundaryTests` valida em tempo de teste que `Factory.Core` não referencia camadas externas, `System.Diagnostics.Process` nem SDKs de IA, e que `Factory.Infrastructure` e `Factory.Agents` não se referenciam entre si.

---

## Como Executar

```bash
# Restaurar e compilar a solução (.NET 10)
dotnet build SoftwareFactory.slnx

# Rodar a suíte de testes determinísticos (xUnit)
dotnet test SoftwareFactory.slnx

# Executar o walkthrough determinístico da FSM (persiste em .factory/work-items/)
dotnet run --project src/Factory.Orchestrator/Factory.Orchestrator.csproj
```

Também há um visualizador interativo passo a passo da FSM em [docs/visual/fsm-visualizer.html](docs/visual/fsm-visualizer.html).

---

## ADRs e Documentação

- [ADR-001: Fluxo com Dois Portões Humanos e Arquitetura em Quatro Projetos (.NET)](docs/adr/001-fluxo-e-arquitetura-base.md)
- [ADR-002: Gate Determinístico de Verificação via Processo de SO e Adaptabilidade Multi-Stack](docs/adr/002-process-build-verifier-multi-stack.md)
