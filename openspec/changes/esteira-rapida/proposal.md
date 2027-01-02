# Proposta: Esteira rápida (CI/CD)

Parte da API da mudança `esteira-rapida` de `comprei-no-topo-app`, onde estão o diagnóstico completo, as decisões do titular (D1 a D3) e o desenho (`design.md`).

## Por quê

Medição de 01/01/2027 nas execuções de `ci-pr.yml` deste repositório:

- 200 execuções recentes: 167 aprovadas, 27 canceladas, 6 com falha. Execução aprovada: 322 s na mediana.
- Espera por máquina: 6 s na mediana e 19 s no percentil 90 (medidor do app, 120 execuções, 02/01/2027). A fila não é gargalo.
- Job `Build, Format & Unit Tests`: 363 a 459 s. Dentro dele, a suíte de unidade leva 109 a 139 s e a coleta de cobertura, que roda a suíte de novo, 165 a 217 s.
- Jobs de integração: 176 a 387 s. `Workload 2` variou de 151 a 322 s no passo dos testes.
- O ruleset `protect-main` exige o ramo atualizado com a `main`: cada merge faz os outros PRs abertos rodarem tudo de novo.
- Um PR só de `docs/` ou `openspec/` roda as quatro integrações com emulador.

## O que muda

1. O merge deixa de exigir o ramo atualizado (D1). A `main` roda a verificação completa antes do deploy, pelo `reuse-verification.cjs` que já existe.
2. Aviso de `main` quebrada: issue `main-quebrada`, aberta e fechada pela esteira de deploy.
3. CI seletiva: PR só de documentação roda só os verificadores Node e Python.
4. A cobertura sai do PR e vai para um workflow diário.
5. Diagnóstico da variação de `Workload 2`.

## O que não muda

- O check obrigatório continua `CI (.NET 10 Build & Test)`.
- As suítes sem instrumentação e com emuladores continuam obrigatórias em todo PR de código.
- Os jobs de integração continuam recompilando a solução (T2 na proposta do app).
- O deploy só publica código verificado.
- Nenhuma rota, contrato ou regra do banco muda.

## Impacto

- **Configuração do GitHub (titular autoriza):** ruleset `protect-main`.
- **Código alterado:** `.github/workflows/ci-pr.yml`, `.github/workflows/deploy-cloudrun.yml`.
- **Código novo:** `tools/ci/changed.cjs` e o teste, `.github/workflows/coverage.yml`.
- **Specs:** delta em `repo-governance-and-cicd`.
- **Dependência entre repositórios:** o classificador e o medidor nascem no app (tarefas 1.1 e 2.1 de lá).

A ordem de execução está em [tasks.md](tasks.md).
