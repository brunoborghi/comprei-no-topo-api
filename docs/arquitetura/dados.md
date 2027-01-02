# Dados

Para quem vai ler ou gravar no Firestore. Ao fim, você sabe em que banco cada dado mora, quem o grava e como uma escrita da carteira evita perda e repetição.

Os campos, tipos e limites estão no [contrato do Firestore](https://github.com/brunoborghi/comprei-no-topo-app/blob/main/openspec/contracts/firestore-contract.json), no repositório do app. Quem pode chamar cada rota está na [matriz de acesso](../referencia/matriz-de-acesso.md). Esta página não repete nenhum dos dois.

## Dois bancos

| Banco | Projeto | Quem entra |
|---|---|---|
| `(default)` | `comprei-no-topo-api` | Só o servidor. As [regras](../../tools/firestore/api.rules) recusam qualquer acesso pelo SDK do cliente |
| Nomeado `ai-studio-compreinotopo-…` | `manifest-camera-vlhpf`, o do Firebase Auth | O app, pelo SDK e sob as [regras](../../tools/firestore/named.rules), e a API nos pontos listados abaixo |

Por que são dois: [decisão 0003](../decisoes/0003-firestore-nomeado-e-sessao-por-titular.md).

## Banco da API

| Grupo | O que guarda | Quem grava | Quem lê |
|---|---|---|---|
| `users/{uid}` e o livro (`assets`, `transactions`, `customProducts`, `corporateEventOverrides`) | Carteira, metas e ajustes do titular | Casos de uso da carteira, em transação | As rotas da carteira e as rotinas, para os titulares configurados |
| `users/{uid}/consolidated` | Resumo, revisão, retornos e patrimônio diário, derivados do livro | A mesma transação da escrita, ou a reconciliação | As rotas da carteira |
| `users/{uid}/operations` e `imports` | Recibos de operação, por sete dias, e o manifesto das importações | A mesma transação da escrita | `GET /operations/{id}` e a retomada da importação |
| `users/{uid}/portfolioBackups` e `planMigrations` | Cópias feitas antes de zerar a carteira e de unir ativos de previdência | O reset e a união | A restauração e a manutenção |
| `users/{uid}/taxInputs` e `planQuotes` | Ajustes fiscais e cotas de previdência | As rotas de imposto e de previdência | O relatório fiscal e o cálculo da carteira |
| Coleções da Bússola em `users/{uid}` | Cartas, respostas, teses e achados já vistos | As rotas de inteligência | O próprio titular |
| `market/shared/*` | Catálogo, eventos, fechamentos, fluxo de investidores, retratos de macro e consumo das fontes | As coletas e as consultas que trazem dado novo | Todas as consultas |
| `marketFundamentals` e `officialIndicators` | Indicadores por fonte e o cálculo próprio | A rotina de fundamentos | As rotas de indicadores |
| `system/*` | Configuração da plataforma, com histórico, e lista de acesso | O administrador | Toda instância, com cache curto |
| `jobControl`, `jobSlots`, `jobRuns` e `taskRuns` | Agenda autorizada, reservas e recibos das tarefas | O executor | O executor |
| `oauthCodes` | Códigos do login OAuth, de uso único e dois minutos | A emissão OAuth | A troca do código |

Nenhum documento de `market`, `marketFundamentals` ou `officialIndicators` traz titular, quantidade ou saldo.

## Banco nomeado

O app grava direto o que é dele: perfil e preferências, notas, alertas, aparelhos e modo rua. A API entra só para:

- ler os alertas ativos, os aparelhos e o estado do modo rua ao avaliar alertas;
- gravar os avisos e os recibos de cada alerta;
- ler os alertas na abertura e na exportação da carteira, quando `Portfolio__NamedAlerts` está ligado;
- gravar a cópia da lista de acesso em `system/access`, para que as regras a consultem.

O limite é do código. O IAM do Firestore alcança o banco inteiro: ver [Segurança](seguranca.md#cópia-da-lista-de-acesso-exceção-ativação-e-retorno).

## Escrita com revisão e recibo

```mermaid
sequenceDiagram
    participant App
    participant API
    participant DB as Firestore (default)
    App->>API: comando + Idempotency-Key + X-Expected-Revision
    API->>DB: o recibo desta chave já existe?
    API->>API: busca dados externos e calcula
    API->>DB: abre a transação e relê livro, trava, revisão e recibo
    alt tudo confere
        API->>DB: grava lançamento, revisão + 1, projeção e recibo
        API-->>App: 200 com o recibo
    else a revisão mudou ou a chave tem outra carga
        API-->>App: 409, nada gravado
    end
```

- **A revisão** impede que um comando feito sobre uma carteira antiga apague o que outro aparelho gravou.
- **O recibo** responde à pergunta "gravou ou não?" quando a resposta se perde. Repetir a mesma chave com a mesma carga devolve o recibo original. Com outra carga, falha.
- **A projeção** sai na mesma transação. Não existe lançamento gravado com total velho.
- **Nada externo entra na transação.** Preços e eventos são lidos antes; a transação só confere e grava.

Cabeçalhos, códigos de resposta e o modo compatível estão em [Portas](portas.md#confirmação-e-recuperação-de-resposta). O porquê está na [decisão 0101](../decisoes/0101-escrita-atomica-com-revisao-e-recibo.md).

As metas por classe têm versão própria, com `If-Match`, e não mudam a revisão do livro.

## Ao criar uma leitura

[AGENTS.md](../../AGENTS.md) pede frequência, páginas, índices, documentos e bytes de cada leitura nova. As leituras completas são paginadas em 250 documentos. A medição e os limites estão em [Leituras da carteira](leituras-da-carteira.md).

Conferido em 2027-01-02.
