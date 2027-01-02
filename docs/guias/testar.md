# Testar a API

Para quem vai validar uma mudança antes do push. Ao fim, você sabe que comandos rodar e o que cada grupo de teste exige da máquina.

## Pré-requisitos

- SDK do `global.json` e Node 22 para os verificadores e os testes de unidade.
- PowerShell 7, Java 25 e o Firestore Emulator 1.23.0 para as integrações.

## Passos

1. Rode os verificadores Node:

   ```bash
   node tools/architecture/check.cjs
   node tools/docs/links_check.cjs
   node --test tools/docs/links_check.test.cjs tools/ci/reuse-verification.test.cjs tools/ci/main-alert.test.cjs tools/ci/changed.test.cjs
   ```

2. Restaure, confira a formatação, compile e rode os testes de unidade:

   ```bash
   dotnet restore CompreiNoTopo.sln
   dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore
   dotnet build CompreiNoTopo.sln -c Release --no-restore
   dotnet test CompreiNoTopo.sln -c Release --no-build --filter 'Category!=Integration'
   ```

3. Rode as integrações com o emulador. O roteiro completo, com as variáveis da captura de contrato e os grupos de suíte, está em [Contratos, seção Reproduzir](../referencia/contratos.md#reproduzir).

## Casos específicos

- **Coleta das posições.** Para testar a carga inicial e as alterações em tempo real, execute os testes com um emulador Firestore descartável em `FIRESTORE_EMULATOR_HOST=127.0.0.1:18631`. O teste usa fontes HTTP simuladas.
- **Regressão opcional com arquivos oficiais.** Para a regressão opcional de 23/12/2026, `OFFICIAL_FIXTURES` aponta para uma pasta local com ZIPs públicos `itr.bin`, `old.bin`, `dfp.bin`, `fii.bin`, `b3.bin` (ITR 2026, ITR 2025, DFP 2025, informe mensal 2026 e COTAHIST diário), `PETR.json` e `VGIP.json` da B3, páginas `iPETR4.html`, `iVGIP11.html`, `iUNIP6.html` do Investidor10 e Company Facts da Alphabet em `sec.bin`. Os arquivos opcionais `sec{CIK}.bin` ampliam a checagem. Sem essa variável os testes determinísticos usam dados sintéticos.
- **Regras do Firestore.** As dependências de teste das Rules são instaladas conforme [Segurança](../arquitetura/seguranca.md).

## Como conferir

A CI do PR repete os mesmos passos. O que ela roda e quando dispensa cada parte está em [Entregar uma mudança](entregar.md).

Conferido em 2027-01-02.
