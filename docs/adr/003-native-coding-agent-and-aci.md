# ADR-003: Primeiro Agente Real (`NativeLlmCodingAgent`), ACI Mínima e Fronteira Multi-Backend

- **Status:** Aceita
- **Data:** 2026-11-27
- **Relacionadas:** ADR-001 (Fluxo e Topologia Base), ADR-002 (Gate Determinístico via SO & Multi-Stack)

## Contexto
Com a casca determinística (Marco 0) e a verificação real via SO (`ProcessBuildVerifier`, Marco 1) concluídas, precisamos substituir o `StubCodingAgent` em `Factory.Agents` pelo primeiro agente real baseado em LLM, preservando o princípio *Deterministic Shell, Probabilistic Core* e mantendo a arquitetura aberta para múltiplos backends futuros (como `Microsoft.Agents.AI.GitHub.Copilot`, Claude Code via ACP ou workers externos).

## Decisões

### 1. Casca Rígida (1 Tentativa = 1 Passada de Edição)
- O `ICodingAgent` atua estritamente na edição de código no workspace; **não** recebe ferramenta de shell nem executa `dotnet build`/`dotnet test`.
- A validação oficial permanece sob controle exclusivo do `WorkflowEngine` via `IBuildVerifier` (ADR-002), que injeta o resumo enxuto da falha na tentativa seguinte até `MaxAttempts = 3`.

### 2. Porta `ICodingAgent` Agnóstica de Backend (2 Classes de Adaptadores)
- `Factory.Core` permanece sem dependência de `Microsoft.Agents.AI` ou `Microsoft.Extensions.AI`.
- A porta `ICodingAgent` suporta dois perfis distintos de implementação em `Factory.Agents`, com modelos de segurança diferentes:
  - **Classe A (In-Process):** `NativeLlmCodingAgent` sobre `IChatClient` + `ChatClientAgent` enxuto (`Microsoft.Agents.AI`), protegido em camada de aplicação (`SafePathGuard` + ferramentas restritas).
  - **Classe B (Externos / *Batteries-Included* — futuro):** agentes como GitHub Copilot SDK (`Microsoft.Agents.AI.GitHub.Copilot`) e Claude Code (ACP), que trazem ACI própria e exigem isolamento em camada de SO/worktree/container (Marco 4/5).
- No Marco 2 implementamos a **Classe A (`NativeLlmCodingAgent`)**, sem adotar `AsHarnessAgent()` para evitar dois orquestradores competindo com o `WorkflowEngine`.

### 3. ACI Mínima In-Process (4 `AIFunction`, sem MCP neste marco)
- Ferramentas expostas via `AIFunctionFactory.Create(...)` diretamente em `Factory.Agents`, todas validadas por `SafePathGuard` e com bloqueio explícito de `.git/`, `bin/` e `obj/`:
  1. `list_files(relativePath, pattern?)` — listagem com teto de entradas.
  2. `read_file(relativePath, startLine?, endLine?)` — leitura com números de linha e aviso explícito em caso de truncamento.
  3. `write_file(relativePath, content)` — criação/escrita explícita dentro do limite de tamanho.
  4. `edit_file(relativePath, oldText, newText)` — substituição exata de bloco com mensagens de erro estruturadas e acionáveis em caso de ausência ou ambiguidade.
- MCP fica reservado para quando houver fronteira real de processo ou integração com ferramentas externas.

### 4. Contenção Interna do Núcleo Probabilístico
Para evitar loops internos de *tool calling* dentro de uma única tentativa da FSM:
1. Teto de iterações por tentativa (`MaximumIterationsPerRequest`).
2. Timeout explícito via `CancellationToken`.
3. Teto de tamanho em leitura/escrita de arquivos.
4. Retorno de domínio estruturado em `Factory.Core` (`AgentExecutionResult` com resumo, arquivos tocados, motivo de parada e contagem básica de uso/tokens).

### 5. Manutenção do `WorkflowEngine` Próprio
- Mantemos a FSM determinística própria em `Factory.Orchestrator` pela simplicidade proporcional, legibilidade do estado em disco e isolamento de APIs `--prerelease`.
- `Microsoft.Agents.AI.Workflows` será reavaliado em `Factory.Orchestrator` quando o fluxo exigir paralelismo real (Fan-Out/Fan-In) ou checkpointing distribuído de longa duração.

## Consequências
- **Positivas:** Controle determinístico de custo/retry, testabilidade completa de `Factory.Agents` com `IChatClient` fake antes de chamar um provedor real, e porta `ICodingAgent` pronta para evoluir para adaptadores externos.
- **Trade-offs:** Construção inicial da ACI mínima (4 funções) em vez de delegar a um harness pronto; ausência de paralelismo multi-agente no orquestrador até haver necessidade concreta.
