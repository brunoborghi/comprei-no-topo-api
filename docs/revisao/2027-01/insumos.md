# Insumos da revisão geral: API

Medido em 02/01/2027, no commit `f10073b` da `main`. Onda 0 da mudança [revisao-geral](../../../openspec/changes/revisao-geral/tasks.md). As versões e os links das listas e das ferramentas estão em `docs/revisao/2027-01/insumos.md` de `comprei-no-topo-app`.

Estes números são medidas, não achados. A auditoria da onda 1 confere cada um no código.

## Resumo

| Medida | Número |
|---|---:|
| gitleaks, histórico inteiro | 16 ocorrências |
| Pacotes NuGet com falha conhecida | 0 |
| Pacotes de ferramentas (npm e Python) com falha conhecida | 2 |
| Scorecard | 4 de 10 |
| Pacotes NuGet diretos atrás de uma versão maior | 13 |
| Avisos dos analisadores no nível recomendado | 545, dos quais 242 em `src/` |
| Exceções de `tools/architecture/baseline.json` | 0 |

## Segredos no histórico (gitleaks 8.30.1)

Histórico inteiro dos ramos publicados em `origin`, com as regras padrão da ferramenta. Aqui ficam só contagens. A saída bruta está em `.revisao/`, pasta local fora do git (seção 5 de `design.md`).

| Regra | Ocorrências |
|---|---:|
| `generic-api-key` | 16 |
| **Total** | **16** |

O gitleaks marca por formato. Ocorrência não quer dizer segredo.

## Dependências com falha conhecida

`dotnet list package --vulnerable --include-transitive`: nenhuma, nos seis projetos.

O osv-scanner 2.8.1 leu também os pacotes npm e Python de `tools/`, que o comando do .NET não vê. São 2 pacotes:

| Gravidade | Falhas conhecidas |
|---|---:|
| Crítica | 0 |
| Alta | 1 |
| Média | 1 |
| Baixa | 1 |

## OpenSSF Scorecard 5.7.0

Nota geral: **4** de 10, no commit `f10073ba`.

| Item | Nota |
|---|---:|
| Binary-Artifacts | 10 |
| Branch-Protection | 3 |
| CI-Tests | 10 |
| CII-Best-Practices | 0 |
| Code-Review | 0 |
| Contributors | 3 |
| Dangerous-Workflow | 10 |
| Dependency-Update-Tool | 0 |
| Fuzzing | 0 |
| License | 0 |
| Maintained | 0 |
| Packaging | não se aplica |
| Pinned-Dependencies | 2 |
| SAST | 0 |
| Security-Policy | 0 |
| Signed-Releases | não se aplica |
| Token-Permissions | 10 |
| Vulnerabilities | 7 |

O Scorecard conta a favor de prática de projeto com várias pessoas. `Code-Review`, `Contributors`, `Maintained` e `CII-Best-Practices` refletem um projeto novo e de uma pessoa só.

## Pacotes atrás da versão mais recente (`dotnet list package --outdated`)

15 pacotes diretos atrás, 13 deles de uma versão maior:

| Pacote | Em uso | Mais recente |
|---|---|---|
| `Google.Cloud.Firestore` | 3.9.0 | 4.7.0 |
| `Microsoft.Extensions.Caching.Memory` | 10.0.0 | 11.0.1 |
| `Microsoft.Extensions.Configuration.Abstractions` | 10.0.0 | 11.0.1 |
| `Microsoft.Extensions.Http` | 10.0.0 | 11.0.1 |
| `Microsoft.Extensions.Http.Resilience` | 10.0.0 | 11.1.0 |
| `Microsoft.IdentityModel.Tokens` | 8.6.1 | 8.26.0 |
| `System.IdentityModel.Tokens.Jwt` | 8.6.1 | 8.26.0 |
| `Microsoft.AspNetCore.Authentication.JwtBearer` | 10.0.0 | 11.0.1 |
| `Microsoft.AspNetCore.OpenApi` | 10.0.0 | 11.0.1 |
| `Microsoft.OpenApi` | 2.7.5 | 3.11.1 |
| `Scalar.AspNetCore` | 2.4.22 | 3.6.0 |
| `coverlet.collector` | 6.0.4 | 10.1.1 |
| `Microsoft.AspNetCore.Mvc.Testing` | 10.0.0 | 11.0.1 |
| `Microsoft.NET.Test.Sdk` | 17.13.0 | 18.13.0 |
| `xunit.runner.visualstudio` | 3.0.2 | 4.0.2 |

Os pacotes `Microsoft.AspNetCore.*` e `Microsoft.Extensions.*` na versão 11 acompanham o .NET 11. O projeto usa o .NET 10, e o Dependabot foi configurado para não propor essa troca. `dotnet list package --deprecated` aponta um pacote: `xunit` 2.9.3, substituído por `xunit.v3`.

## Analisadores do SDK no nível recomendado

SDK 10.0.405, sem tratar aviso como erro. Cada posição no código conta uma vez por regra.

```sh
dotnet build CompreiNoTopo.sln -c Release --no-incremental -p:AnalysisLevel=latest -p:AnalysisMode=Recommended -p:TreatWarningsAsErrors=false
```

| Regra | Domain | Application | Infrastructure | Api | tests | tools | Total |
|---|---:|---:|---:|---:|---:|---:|---:|
| `CA1305` | 2 | 3 | 25 | 0 | 116 | 0 | 146 |
| `CA1848` | 0 | 0 | 77 | 11 | 0 | 0 | 88 |
| `CA1861` | 0 | 1 | 5 | 7 | 71 | 0 | 84 |
| `CA1707` | 0 | 0 | 0 | 0 | 73 | 0 | 73 |
| `CA1822` | 7 | 6 | 8 | 0 | 1 | 0 | 22 |
| `CA1310` | 0 | 3 | 7 | 1 | 10 | 0 | 21 |
| `CA1859` | 0 | 0 | 7 | 0 | 12 | 0 | 19 |
| `CA1869` | 0 | 6 | 0 | 1 | 12 | 0 | 19 |
| `CA1001` | 0 | 0 | 15 | 0 | 1 | 0 | 16 |
| `CA1873` | 0 | 0 | 9 | 3 | 0 | 0 | 12 |
| `CA1068` | 0 | 4 | 4 | 0 | 0 | 0 | 8 |
| `CA1862` | 0 | 1 | 4 | 0 | 3 | 0 | 8 |
| `CA1720` | 0 | 6 | 0 | 0 | 0 | 0 | 6 |
| `CA1725` | 0 | 0 | 3 | 2 | 0 | 0 | 5 |
| `CA1826` | 0 | 1 | 3 | 0 | 0 | 0 | 4 |
| `CA1863` | 0 | 0 | 3 | 0 | 1 | 0 | 4 |
| `CA1711` | 0 | 3 | 0 | 0 | 0 | 0 | 3 |
| `CA1716` | 0 | 3 | 0 | 0 | 0 | 0 | 3 |
| `CA2208` | 0 | 0 | 0 | 0 | 0 | 2 | 2 |
| `CA1050` | 0 | 0 | 0 | 0 | 1 | 0 | 1 |
| `CA1512` | 0 | 1 | 0 | 0 | 0 | 0 | 1 |
| **Total** | **9** | **38** | **170** | **25** | **301** | **2** | **545** |

## Inventários que já existem

| Inventário | Tamanho |
|---|---:|
| `tools/architecture/baseline.json` | 0 exceções |

O verificador `tools/architecture/check.cjs` exige que a lista continue vazia.
