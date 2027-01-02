# Comprei no Topo · API

Para quem chega à API do Comprei no Topo. Ao fim, você sabe onde está cada assunto e por onde começar.

A API guarda a carteira de cada titular, calcula os números e é a única porta do app para dados de mercado e para a IA. O que o produto é, para quem e como se usa está na documentação do [app](https://github.com/brunoborghi/comprei-no-topo-app/blob/main/docs/index.md).

## Por onde começar

| Você quer | Comece por | O que encontra |
|---|---|---|
| Subir a API na sua máquina | [Rodar a API localmente](guias/rodar.md) | Variáveis, comando e como conferir |
| Mudar código | [Testar a API](guias/testar.md) e [Entregar uma mudança](guias/entregar.md) | Os comandos de validação e o que a CI exige |
| Publicar ou operar | [Publicar no Cloud Run](guias/deploy.md) e [Operar as rotinas](guias/rotinas.md) | Identidades, segredos, variáveis e coletas agendadas |
| Saber a regra | [Regras do repositório](../AGENTS.md) e [a especificação da API](../openspec/project.md) | O que vale para pessoas e agentes, e onde mora cada requisito |

## O que já está aqui

- **Guias:** [rodar](guias/rodar.md), [testar](guias/testar.md), [entregar](guias/entregar.md), [publicar no Cloud Run](guias/deploy.md) e [operar as rotinas](guias/rotinas.md).
- **Referência:** [contratos e testes](referencia/contratos.md) e [rotas](referencia/rotas.md).
- **Arquitetura:**
  - [segurança](arquitetura/seguranca.md): identidade, sessão, regras do Firestore e ativação;
  - [autoridade financeira](arquitetura/autoridade-financeira.md), [portas](arquitetura/portas.md) e [rotinas](arquitetura/rotinas.md);
  - [leituras da carteira](arquitetura/leituras-da-carteira.md) e [extrato](arquitetura/extrato.md);
  - [dependências dos endpoints](arquitetura/dependencias-dos-endpoints.md) e [aceite e manutenção](arquitetura/aceite-e-manutencao.md);
  - [fontes de mercado](arquitetura/fontes-de-mercado.md);
  - desenhos por assunto: [edição de lançamentos](arquitetura/edicao-de-lancamentos.md), [previdência por cotas](arquitetura/previdencia-por-cotas.md) e [renda fixa por contrato](arquitetura/renda-fixa-generica.md).
- **Decisões:** o registro [0000. Como documentamos](https://github.com/brunoborghi/comprei-no-topo-app/blob/main/docs/decisoes/0000-como-documentamos.md) vale para os dois repositórios e fica no app. Os registros da API ainda não foram escritos.
- **Histórico:** documentos de etapas encerradas, em `historico/`: a [retirada das operações administrativas de mercado](historico/e03.md), o [estudo da migração para .NET 10](historico/estudo-dotnet10.md) e a [publicação da etapa 2](historico/release-24.md). Não são regra em vigor.

Várias páginas de arquitetura ainda trazem no título o nome da etapa em que nasceram (E01 a E10). O conteúdo continua valendo.

## Onde mora cada coisa

Requisito mora em `openspec/specs/`. Os contratos moram em `openspec/contracts/` do app. A lista de rotas está no contrato e no Scalar. Esta documentação explica e aponta: não repete lista de campos nem de rotas.

Conferido em 2027-01-02.
