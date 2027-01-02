# 0103 · Identidade de execução separada da de deploy

Para quem concede permissão no Google Cloud. Ao fim, você sabe que conta faz o quê e por que elas não se misturam.

- **Estado:** em vigor
- **Data:** 2026-12-26
- **Origem:** [segurança, seção Separar as identidades](../arquitetura/seguranca.md#2-separar-as-identidades) e [rotinas](../arquitetura/rotinas.md#entrada-privada-do-executor)

## Contexto

O serviço começou rodando com a conta padrão do Compute, que tinha o papel de Editor. Quem conseguisse executar código na API herdaria o poder sobre o projeto inteiro. E quem publica não precisa ler a carteira de ninguém.

## Opções

1. **Uma conta para tudo.** Menos configuração, e qualquer falha alcança tudo.
2. **Uma conta por função,** cada uma só com o que usa.

## Decisão

Opção 2:

| Função | O que pode |
|---|---|
| Execução da API | Ler e gravar nos bancos indicados, ler os segredos que usa e consultar a situação de uma conta no Firebase |
| Deploy | Publicar o serviço e agir em nome das contas de execução e de build. Não lê segredos do projeto |
| Invocação das rotinas | Só chamar o executor privado |
| Execução das rotinas | O executor exige uma conta diferente da conta da API |
| Migração | Temporária, usada apenas na janela de corte |

## Consequências

- O workflow de deploy não publica sem `GCP_RUNTIME_SERVICE_ACCOUNT`, e recusa se ela for a conta de deploy ou outra que não a dedicada.
- Um segredo novo exige conceder o acesso àquele segredo para a conta que o lê. Esquecer isso impede a revisão de subir, e o tráfego fica na anterior.
- O papel do Firestore alcança o banco inteiro. A separação por documento continua a cargo do código e das regras.

Conferido em 2027-01-02.
