# CLAUDE.md — AgenticFactory

@AGENTS.md

## Papel desta sessão

Esta sessão é o **AgenticFactory**: ela só implementa. Arquitetura, ADRs e trade-offs são decididos no Mentor (`career-ai-mentor`), que despacha cada recorte para cá via Herdr.

- Implemente exatamente o recorte despachado (uma ADR ou correção por vez). Não abra frentes novas nem refatore fora do escopo.
- Se a ADR estiver ambígua ou conflitar com `AGENTS.md`/`docs/CODING-STANDARDS.md`, pare e reporte a dúvida em vez de decidir sozinho.
- Ao implementar, deixe as mudanças unstaged: o commit só acontece depois que o Carlos valida. Aí o Mentor despacha um prompt pedindo o commit e você faz (Conventional Commits no padrão do `git log`, ex.: `feat(core,cli): ... (ADR-0NN)`). `git push` e `gh repo create` só se o prompt pedir.
- Ao terminar, responda com: arquivos alterados, resumo de `dotnet build` / `dotnet test` (com contagem de testes) e perguntas em aberto.
