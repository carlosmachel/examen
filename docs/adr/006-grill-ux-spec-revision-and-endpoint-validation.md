# ADR-006: Correções de Dogfooding — `revise-spec`, `NativeGrillAgent` Ancorado no Workspace, Progresso na CLI e Fail-Fast de Endpoint

- **Status:** Aceita
- **Data:** 2026-12-04
- **Relacionadas:** ADR-001 (Fluxo com 2 Portões Humanos), ADR-004 (`Factory.Cli` & Control Plane vs Data Plane), ADR-005 (`IGrillAgent` & `factory grill`)

## Contexto
No primeiro *dogfooding* real do comando `factory grill` sobre o repositório cobaia `Repo2Mermaid` (Marco 3), cinco defeitos concretos de UX, confiabilidade e aderência arquitetural apareceram em produção local:

1. **Loop incompleto no Ponto Humano 1 (HITL 1):** `WorkItemContext` já possuía `RequestSpecRevision(...)` (`AwaitingSpecApproval -> Draft`), mas `Factory.Cli` não expunha um comando `revise-spec` para revisar `spec.md`/`adr.md` com base em feedback humano e resubmeter atomicamente ao HITL 1.
2. **Alucinação de contexto no `NativeGrillAgent`:** o agente podia fazer perguntas ou gerar Spec/ADR sem inspecionar previamente o workspace (ex.: confundir `.slnx` em XML com `.sln` legado em texto).
3. **Ergonomia ruim na entrevista de terminal:** o agente combinava múltiplas sub-perguntas em uma única rodada e respondia em inglês mesmo quando a ideia/feedback do humano estava em português.
4. **Silêncio absoluto durante chamadas ao LLM:** esperas de vários segundos em `grill`, `revise-spec` e `run` não davam sinal de vida no terminal.
5. **Falha tardia por endpoint Azure malformado:** configurar `AZURE_OPENAI_ENDPOINT` com paths de API (`/openai/v1`, `/openai/deployments/...`, `/api/projects/...`) passava na validação de URI e só falhava depois com erro HTTP 404 pouco acionável.

## Decisões

### 1. Comando `factory revise-spec` (Fechamento do Loop HITL 1)
- Estender `GrillSessionRequest` em `Factory.Core` de forma 100% retrocompatível com 3 campos opcionais: `ExistingSpecMarkdown`, `ExistingAdrMarkdown` e `RevisionFeedback`.
- Expor `revise-spec --workspace <dir> --state-dir <dir> --id <id> --feedback <msg> [--max-rounds <n>] [--actor <name>] [--max-iterations <n>] [--timeout-seconds <n>] [--stub]` em `Factory.Cli`:
  - Valida Control Plane vs Data Plane (`ControlDataPlaneGuard`), existência do workspace, existência do `WorkItem` em estado `AwaitingSpecApproval` e existência dos arquivos `SpecPath`/`AdrPath` validados por `SafePathGuard`.
  - Compartilha o mesmo loop interativo do `grill` (`/done`, `/cancel`, guard determinístico de `ForceFinalize`, `stdin`/`stdout`/`stderr` injetáveis).
  - **Atomicidade:** apenas quando `finalDraft` converge com sucesso executa `RequestSpecRevision` (`AwaitingSpecApproval -> Draft`), grava os documentos atualizados via escrita atômica (arquivo temporário + `File.Move`), executa `SubmitForSpecApproval` (`Draft -> AwaitingSpecApproval`) e salva no `JsonFileWorkItemStore`. Em `/cancel`, timeout ou falha, nenhum arquivo ou estado é alterado.

### 2. `NativeGrillAgent` Ancorado no Workspace, 1 Pergunta Atômica e Mesmo Idioma
- Atualizar `DefaultSystemInstructions` e `BuildPrompt` do `NativeGrillAgent` para exigir:
  1. **Inspeção read-only obrigatória** (`list_files` + `read_file` de arquivos estruturais como `.slnx`, `.sln`, `.csproj`, `package.json`, `README.md`) antes de perguntar ou redigir Spec/ADR — proibindo assumir stack ou formato sem leitura real.
  2. **Mesmo idioma do usuário** (`InitialIdea` / `RevisionFeedback`) em perguntas, `spec_markdown`, `adr_markdown` e `summary`.
  3. **Exatamente 1 pergunta curta e atômica por rodada** quando `status == "needs_more_info"`, com opções curtas e recomendação quando aplicável.
  4. Em modo de revisão, injetar `ExistingSpecMarkdown`, `ExistingAdrMarkdown` e `RevisionFeedback` preservando decisões válidas e resolvendo integralmente o feedback humano.
- Elevar o padrão de `--max-rounds` em `grill` e `revise-spec` de `5` para `8` para acomodar 1 pergunta curta por rodada.

### 3. Indicador de Progresso em `stderr` (`CliProgressIndicator`)
- Introduzir `CliProgressIndicator` em `Factory.Cli` baseado em `PeriodicTimer`, escrevendo atualizações periódicas exclusivamente em `stderr` (ex.: `[progress] Waiting for model... (3s)`) durante chamadas ao LLM em `grill`, `revise-spec` e `run`, com parada limpa via `IAsyncDisposable`.
- Manter o intervalo configurável/injetável em `FactoryCliApp` (default `3s`) e não poluir `stdout` nem execuções offline `--stub`.

### 4. Fail-Fast de Endpoint em `AzureOpenAiOptions` e `AzureOpenAiChatClientFactory`
- Rejeitar com `InvalidOperationException` (mapeada para `CliExitCodes.ConfigurationError`) qualquer `AZURE_OPENAI_ENDPOINT` cujo path contenha `/openai` (ex.: `/openai/v1`, `/openai/deployments/...`) ou `/api/projects`, orientando explicitamente a informar apenas a URL base do recurso (`https://<resource>.openai.azure.com/` ou `https://<resource>.cognitiveservices.azure.com/`).

## Consequências
- **Positivas:** O ciclo completo do Checkpoint 1 (`grill` -> `revise-spec` -> `approve-spec`) fecha de forma atômica na CLI; entrevistas ficam mais rápidas, naturais e ancoradas em fatos reais do repositório; esperas de rede dão retorno visual sem quebrar automação de `stdout`; erros de endpoint falham imediatamente com diagnóstico acionável.
- **Trade-offs:** Entrevistas de 1 pergunta por vez podem consumir mais rodadas (mitigado pelo novo teto padrão de `8` rodadas e `/done`); a escrita atômica de dois arquivos (`spec` e `adr`) continua dependente do filesystem local (mitigada gravando ambos em arquivos temporários antes da substituição final).
