# Visão geral da API

Para quem quer entender de que partes a API é feita e com quem ela conversa. Ao fim, você sabe o que roda onde e por que caminho um dado chega ao app.

## Contêineres

```mermaid
flowchart TB
    app["App Flutter<br/>Web, Android e iOS"]
    adm["Administrador<br/>telas do app, e o Scalar se ativado"]

    subgraph fb["Google Cloud · manifest-camera-vlhpf"]
        auth["Firebase Auth<br/>login com Google"]
        named[("Firestore nomeado<br/>perfil, alertas, avisos,<br/>aparelhos e modo rua")]
        fcm["Firebase Cloud Messaging"]
    end

    subgraph gcp["Google Cloud · comprei-no-topo-api"]
        api["API .NET 10<br/>Cloud Run público"]
        worker["Executor de rotinas<br/>Cloud Run privado, mesma imagem"]
        db[("Firestore (default)<br/>carteira, mercado e operação")]
        sm["Secret Manager"]
        gcs[("Cloud Storage<br/>arquivos de apoio, só leitura")]
    end

    gha["GitHub Actions<br/>CI, deploy e rotinas"]
    fontes["Fontes de mercado<br/>BRAPI, Yahoo, B3, BCB,<br/>Tesouro, CVM, SEC e outras"]
    gemini["Gemini"]
    ga["Google Analytics 4"]

    app -->|"Bearer do Firebase"| api
    adm -->|"Firebase ou OAuth com PKCE"| api
    app --> auth
    app -->|"SDK, sob as regras"| named
    app -.->|"eventos de uso"| ga
    api -->|"chaves públicas e situação da conta"| auth
    api --> db
    api -->|"alertas, modo rua e cópia da lista de acesso"| named
    api --> fontes
    api --> gemini
    sm -->|"segredos montados"| api
    sm -->|"segredos montados"| worker
    gcs --> api
    gha -->|"deploy por WIF"| api
    gha -->|"chamada com OIDC"| worker
    worker --> fontes
    worker --> db
    worker -->|"avisos"| named
    worker --> fcm
```

## O que cada parte faz

| Parte | Papel | Onde saber mais |
|---|---|---|
| **API** | Única porta do app para mercado e IA e dona da carteira: valida a sessão, calcula e grava | [Camadas](camadas.md) e [Rotas](../referencia/rotas.md) |
| **Executor de rotinas** | A mesma imagem com `Jobs__Role=worker`. Só atende as tarefas e a sonda de saúde, e exige invocação autenticada | [Rotinas](rotinas.md) |
| **Firestore `(default)`** | Livro do titular, projeções, recibos, dados de mercado compartilhados e controle das tarefas. O SDK do cliente não tem acesso | [Dados](dados.md) |
| **Firestore nomeado** | Dados que o próprio app grava: perfil, alertas, aparelhos e modo rua. Fica no projeto do Firebase | [Dados](dados.md) e [Segurança](seguranca.md) |
| **Secret Manager** | Chave de assinatura OAuth e chaves da BRAPI e do Gemini | [Variáveis e segredos](../referencia/variaveis-e-segredos.md) |
| **Cloud Storage** | Arquivos de mercado e de retorno montados como volume somente leitura | [Segurança](seguranca.md) |
| **GitHub Actions** | Valida, publica e dispara as rotinas. Não há agendador dentro da API | [Rotinas agendadas](../referencia/rotinas-agendadas.md) |
| **Fontes de mercado** | Preços, proventos, indicadores, índices e notícias | [Fontes de mercado](fontes-de-mercado.md) |
| **Gemini** | Textos da IA, sempre chamado pelo servidor | [Decisão 0104](../decisoes/0104-ia-com-fallback-sem-analise-falsa.md) |
| **Google Analytics 4** | Medição de uso. É o app que envia; a API não manda eventos | [Medição, na documentação do app](https://github.com/brunoborghi/comprei-no-topo-app/blob/main/docs/guias/medicao.md) |

## Três caminhos

**Uma consulta.** O app envia o token do Firebase. A API confere assinatura, e-mail verificado e lista de acesso, tira o titular do token e lê o Firestore ou a fonte de mercado. O que vem pronto do armazenamento não chama fonte externa.

**Uma gravação.** O app envia a revisão que conhece e uma chave de operação. A API relê o livro dentro da transação e grava lançamento, revisão, projeção e recibo de uma vez. Ver [Dados](dados.md#escrita-com-revisão-e-recibo).

**Uma coleta.** O GitHub Actions dispara o workflow, que pede um token OIDC e chama o executor. Ele reserva a tarefa, busca as fontes e grava o resultado compartilhado. As consultas da API leem esse resultado. Nenhum papel da API mantém trabalho em segundo plano depois da resposta.

## Limites que valem para tudo

- O app nunca recebe chave da BRAPI ou do Gemini.
- O titular vem do token. Um identificador diferente no pedido é recusado.
- Dado de mercado é compartilhado e não carrega estado de ninguém. Cache de carteira leva titular e revisão na chave.
- O site do app na Web fica no Render, fora deste projeto. O CORS só aceita as origens declaradas.

Conferido em 2027-01-02.
