# Rodar a API localmente

Para quem vai subir a API na própria máquina. Ao fim, você tem a API respondendo em `localhost` e o Scalar aberto.

## Pré-requisitos

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), na versão de `global.json`
- Projeto Firebase configurado (`manifest-camera-vlhpf` é o do produto). O login local exige um e-mail na lista de acesso.

## Passos

1. Defina as variáveis. `ASPNETCORE_ENVIRONMENT` é obrigatória na máquina local: sem ela, a API assume produção e para na partida, pedindo chave OAuth e origem HTTPS. As duas últimas são opcionais: sem `BRAPI_TOKEN` e sem `GEMINI_API_KEY` a API sobe do mesmo jeito.

   ```bash
   export ASPNETCORE_ENVIRONMENT="Development"
   export ALLOWED_EMAILS="<seu-email>"
   export FIREBASE_PROJECT_ID="manifest-camera-vlhpf"
   export FIREBASE_WEB_API_KEY="<sua-web-api-key-publica-do-firebase>"
   export FIREBASE_APP_ID="<seu-app-id-do-firebase>"
   export BRAPI_TOKEN="<opcional>"
   export GEMINI_API_KEY="<opcional>"
   ```

   No PowerShell, cada linha vira `$env:NOME = "valor"`.

2. Suba a API a partir da raiz do repositório:

   ```bash
   dotnet run --project src/CompreiNoTopo.Api
   ```

   A porta é a da variável `PORT`. Sem ela, 5080.

## Como conferir

Abra o Scalar, que só é servido em desenvolvimento ou com ativação explícita:

- `http://localhost:5080/scalar`
- OpenAPI 3.1 JSON: `http://localhost:5080/openapi/v1.json`
- `GET http://localhost:5080/api/health` responde sem login.

## O que funciona sem credencial

Sem credencial do Google Cloud na máquina, a partida registra o aviso `Firestore ADC indisponível`. Isso é esperado. A API sobe, e a saúde, o Scalar e as recusas `401` funcionam. O que depende do banco responde `503`.

Não aponte a máquina local para o banco de produção a fim de testar uma mudança. Use o emulador, conforme [Testar a API](testar.md).

O que cada rota faz está em [Rotas](../referencia/rotas.md). O que cada variável faz está em [Variáveis e segredos](../referencia/variaveis-e-segredos.md).

Conferido em 2027-01-02.
