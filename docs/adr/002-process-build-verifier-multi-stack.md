# ADR-002: Gate Deterministico de Verificacao via Processo de SO e Adaptabilidade Multi-Stack

- **Status:** Aceita
- **Data:** 2026-11-26
- **Contexto:** A `SoftwareFactory.sln` possui maquina de estados deterministica, persistencia atomica e protecao contra *path traversal* em .NET 10 (`ADR-001`), mas ainda precisa de verificacao real no sistema operacional (comecando por `dotnet build` e `dotnet test`) sem confiar na resposta textual do agente, sem vazar `System.Diagnostics.Process` para `Factory.Core`, sem inflar `WorkItemContext.json` com logs brutos e mantendo o nucleo agnostico para suportar futuras stacks (como .NET/Blazor, Rust/Tauri, Node/Frontend, Python e cenarios fullstack).

## Decisao

1. **Porta Agnostica em `Factory.Core` e Modelos Tipados:**
   - Definir em `Factory.Core` o contrato de verificacao e os tipos de alvo/etapa/resultado/evidencia em termos neutros de stack (alvo/diretorio de execucao, etapas explicitas com argumentos, `Succeeded`, `ExitCode`, `TimedOut`, `Duration`, resumo/cabecalho enxuto e referencia de log), sem referencias a `System.Diagnostics.Process`, comandos especificos (`dotnet`, `cargo`, `npm`, `pytest`) ou APIs de filesystem.
   - Estruturar o contrato de `WorkItem` / alvo de execucao para permitir associar a stack ou adaptador correspondente sem acoplar o dominio a arquivos especificos de ecossistema (`.sln`, `package.json`, `Cargo.toml`, `pyproject.toml`).

2. **Adaptadores Concretos por Stack em `Factory.Infrastructure` (Iniciando por .NET):**
   - Implementar na `Factory.Infrastructure` o adaptador de verificacao via processo do SO para `.NET` (`dotnet build` e `dotnet test` em etapas explicitas).
   - Manter a estrutura aberta para adicionar adaptadores dedicados a outras stacks no futuro (ex.: `Node/Frontend`, `Blazor`, `Rust/Tauri`, `Python`) sem alterar regras de estado em `Factory.Core`.

3. **Execucao Isolada, Timeout e Encerramento da Arvore de Processos:**
   - Configurar `ProcessStartInfo` com `UseShellExecute = false`, `CreateNoWindow = true`, `ArgumentList` explicita (sem concatenacao vulneravel de string de comando) e `WorkingDirectory` validado contra o workspace permitido (`SafePathGuard`), falhando de forma controlada se o diretorio for invalido ou estiver fora do escopo.
   - Suportar `CancellationToken` e `timeout` configuravel (via `CancellationTokenSource.CreateLinkedTokenSource`), encerrando o processo e processos filhos com `Kill(entireProcessTree: true)` em caso de timeout ou cancelamento.

4. **Sem Log Bruto em `WorkItemContext.json`: Referencia de Log, Resumo Enxuto e Evidencia:**
   - Consumir `StandardOutput` e `StandardError` de forma assincrona antes da conclusao de `WaitForExitAsync` para evitar *deadlock* de buffer.
   - **Nao persistir logs brutos ou extensos dentro de `WorkItemContext.json`.** O estado/evidencia deve guardar apenas o resultado objetivo (`Succeeded`, `ExitCode`, `TimedOut`, `Duration`), um cabecalho/resumo enxuto (status, comando e trecho relevante de diagnostico) e a referencia do caminho do arquivo de log em disco (quando gerado).
   - Tratar falhas na gravacao do arquivo de log de forma segura para nao derrubar a verificacao principal, registrando o ocorrido sem quebrar o fluxo.
   - Em cenarios que envolvem multiplas partes ou camadas (ex.: backend e frontend), exigir evidencias das verificacoes correspondentes para o Ponto Humano 2 de aceite.

## Alternativas Consideradas

- **Salvar o log bruto completo dentro de `WorkItemContext.json`:** descartada porque infla o arquivo de estado, degrada leitura/escrita atomica e polui o contexto repassado ao fluxo.
- **Acoplar o contrato do `Factory.Core` diretamente a `dotnet build` / `dotnet test`:** descartada porque dificultaria evoluir a fabrica para projetos em Blazor, Rust/Tauri, frontend Node ou outras stacks sem refatorar o dominio.
- **Confiar na afirmacao do agente de que build e testes passaram:** descartada por violar a verificacao independente e deterministica via sistema operacional.
- **Implementar adaptadores para todas as stacks (Node, Rust, Python) desde ja:** descartada para evitar complexidade antecipada antes de validar o adaptador `.NET` na `SoftwareFactory.sln` e na cobaia `Repo2Mermaid`.

## Restricoes de Implementacao

- `Factory.Core` nao pode referenciar `System.Diagnostics.Process`, SDKs de IA ou APIs diretas de sistema de arquivos.
- `WorkingDirectory` deve ser validado com `SafePathGuard` / normalizacao de caminho antes de iniciar o processo, retornando falha controlada sem excecao nao tratada quando invalido.
- Processos filhos devem ser encerrados em timeout ou cancelamento (`Kill(entireProcessTree: true)`).
- `WorkItemContext.json` nao pode receber log bruto; deve conter apenas resumo/cabecalho enxuto e referencia de arquivo de log (com tratamento seguro se a escrita do log falhar).
