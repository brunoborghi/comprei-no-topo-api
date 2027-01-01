## Resumo

<!-- Descreva o que muda e por quê. -->

## Change OpenSpec / Contratos
- [ ] Referencia uma change OpenSpec (se aplicável): `openspec/changes/<id>`
- [ ] Impacto em `openapi.yaml` ou `firestore-contract.json`, em `openspec/contracts/` do app, revisado (ou N/A)

## Checklist de Validação
- [ ] `dotnet build -c Release` verde (ou validado pelo `CI (.NET 10 Build & Test)`)
- [ ] Testes unitários executados / atualizados (`dotnet test`)
- [ ] Nenhum segredo ou chave estática adicionada ao código

## Arquitetura e operação

- [ ] Revisei [AGENTS.md](../AGENTS.md), as dependências e o proprietário da escrita.
- [ ] Registrei método, alias, capacidade, titular e testes negativos, ou expliquei por que não se aplicam.
- [ ] Comparei a captura com o Flutter e executei os testes obrigatórios sem ignorados.
- [ ] Registrei custo por ação, impacto nos dados e reversão quando aplicável.

## Evidências para revisão

Seguir [o padrão de entrega](../CONTRIBUTING.md). Omitir dados sensíveis e justificar o que não se aplica.

- Cenário, teste de regressão e resultado por ambiente e revisão
- Risco, acesso negado e dados que podem chegar aos logs
- Tempo de CI, custo da operação e reversão
- Pendências, bloqueios e vínculo da mudança irmã, quando houver
