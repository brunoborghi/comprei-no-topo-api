# Rodar a API localmente

Para quem vai subir a API na própria máquina. Ao fim, você tem a API respondendo em `localhost` e o Scalar aberto.

## Pré-requisitos

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Projeto Firebase configurado (`manifest-camera-vlhpf` é o do produto). O login local exige um e-mail na lista de acesso.

## Passos

1. Defina as variáveis. As duas últimas são opcionais: sem `BRAPI_TOKEN` e sem `GEMINI_API_KEY` a API sobe do mesmo jeito.

   ```bash
   export ALLOWED_EMAILS="<seu-email>"
   export FIREBASE_PROJECT_ID="manifest-camera-vlhpf"
   export FIREBASE_WEB_API_KEY="<sua-web-api-key-publica-do-firebase>"
   export FIREBASE_APP_ID="<seu-app-id-do-firebase>"
   export BRAPI_TOKEN="<opcional>"
   export GEMINI_API_KEY="<opcional>"
   ```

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

O que cada rota faz está em [Rotas](../referencia/rotas.md). Para rodar os testes, siga [Testar a API](testar.md).

Conferido em 2027-01-02.
