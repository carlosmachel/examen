# ADR-001: Fluxo com Dois Portoes Humanos e Arquitetura em Quatro Projetos (.NET)

- **Status:** Aceita
- **Data:** 2026-11-26
- **Contexto:** Construir a `SoftwareFactory.slnx` em C# / .NET (clean room) com `Microsoft.Agents.AI` e SDK oficial de MCP mantendo controle humano sobre arquitetura e especificacao, sem criar gargalo operacional na revisao manual de codigo.

## Decisao

1. **Fluxo Enxuto com 2 Pontos Humanos (HITL) + Teto Automatico:**
   - **Ponto Humano 1 (Entrada - Grill & Spec/ADR):** nenhuma implementacao inicia sem sabatina (*grilling*) previa e aprovacao formal da especificacao e decisoes arquiteturais.
   - **Loop Intermediario Autonomo:** execucao confinada com verificacao deterministica via SO (`dotnet build` e `dotnet test`) e limite automatico de tentativas (`MaxAttempts = 3`). Se atingir o limite, a execucao pausa automaticamente e devolve o controle ao humano.
   - **Ponto Humano 2 (Saida - Aceite com Evidencia):** aceite final baseado em evidencia verificavel (build/testes verdes, diff aderente a spec e execucao real do artefato), evitando gargalo de revisao manual linha a linha.

2. **Separacao em 4 Projetos por Eixo de Mudanca e Isolamento:**
   - `Factory.Core`: regras de estado, `WorkItemContext`, transicoes deterministicas e contratos de portas, sem dependencias de I/O ou SDK de IA.
   - `Factory.Infrastructure`: adaptadores deterministicos de sistema operacional, persistencia, Git, MCP e telemetria.
   - `Factory.Agents`: agentes especializados (`Microsoft.Agents.AI` / `IChatClient`) com contratos tipados e ferramentas restritas.
   - `Factory.Orchestrator`: ponto de composicao e motor deterministico do fluxo.

## Alternativas Consideradas

- **Tres portoes humanos formais desde o inicio:** descartada nesta fase para reduzir atrito operacional e estados intermediarios desnecessarios, mantendo a parada automatica por teto de falhas como mecanismo de protecao.
- **Orquestracao livre controlada por LLM:** descartada porque compromete previsibilidade, auditabilidade e testabilidade sem custo de tokens.

## Restricoes de Implementacao

- `Factory.Core` nao pode referenciar SDKs de IA, `System.Diagnostics.Process` ou APIs diretas de sistema de arquivos.
- Toda escrita em disco deve validar caminhos contra *path traversal* e persistir estado de forma atomica.
- Mudancas de estado ocorrem exclusivamente via transicoes validadas na FSM deterministica.
