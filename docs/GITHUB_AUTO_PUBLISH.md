# GitHub Auto-Publish e Sync Seguro na Abertura

> Baseado no Orbita Studio `0.3.18` (branch `feature/github-auto-publish`).
> Regra do dono: todo projeto criado no Orbita já sobe para o GitHub,
> sempre privado, sem travar a criação quando não dá para publicar.
> E ao abrir o Orbita, ele busca atualização sem embolar edição local.

## O que muda

### 1. Todo projeto novo vira repo privado no GitHub
- Ao criar um projeto em `StudioFiles.CreateProjectAsync`, o Orbita tenta publicar
  o workspace no GitHub como repositório **privado — sempre, sem exceção
  e sem flag para público nesta versão**.
- O nome do repo é o nome do projeto "slugificado": minúsculas, hífen,
  sem acento e sem espaço. Ex.: `Atlas v3 — Piloto` vira `atlas-v3-piloto`.
- Antes do primeiro push, o Orbita garante um `.gitignore` com
  `.env`, `.env.*` (`!.env.example`), `.token`, `.tokens`, `*.token`, `.secrets`,
  `*.pem`, `*.key`, `node_modules/`, `bin/`, `obj/`, `*.sqlite*` e faz o
  commit inicial apenas do `.gitignore` (`--only`). **`.env`, tokens e chaves
  nunca entram no commit — se houver arquivo sensível já staged ou rastreado
  no repositório (`git ls-files`), a publicação é abortada.**
- Se a pasta do projeto for subpasta de outro repositório Git (verificado de forma
  **fail-closed**, inclusive caminhando diretórios pais se `git rev-parse` falhar),
  a publicação é abortada sem inicializar `.git` e sem tocar no repositório pai.
- O resultado fica guardado em `projeto.json`:
  - `GithubRepo` — ex. `<seu-usuario>/atlas-v3-piloto`
  - `GithubUrl` — ex. `https://github.com/<seu-usuario>/atlas-v3-piloto`
  - `GithubPrivate` — `true` somente quando confirmado como privado no GitHub
  - `GithubPendingSync` — `true` quando a publicação não completou
  - `GithubLastSyncUtc` — último push com sucesso
  - `GithubLastError` — motivo curto da última falha (nunca contém token)
- `projeto.json` antigo continua funcionando: os campos novos são opcionais
  e o padrão é "sem GitHub".

### 2. Como ele publica (ordem de tentativa)
1. **`gh` (GitHub CLI)** — `gh repo create <slug> --private --source <workspace> --remote origin`,
   quando o `gh` está instalado e autenticado (`gh auth status`), seguido de confirmação
   de privacidade (`gh repo view ... --json nameWithOwner,url,isPrivate`) e um único `git push`.
   Se o repo já existir no GitHub, ele só adota o remote e faz push se confirmar `isPrivate == true`;
   se for público (ou não for possível confirmar), aborta sem push, remove qualquer `origin`
   recém-adicionado e não grava `GithubPrivate=true`.
2. **API do GitHub** — `POST /user/repos` com token de `ORBITA_GITHUB_TOKEN`
   (ou `gh auth token` quando não há env). Confirma `private == true`, adiciona `origin`
   e faz o push usando o token via `http.extraheader` temporário em variável de ambiente
   (sem gravar em `.git/config` e sem vazar em log).
3. **Sem gh e sem token** — não trava nada: o projeto é criado só local,
   marcado como `GithubPendingSync=true`, com o motivo em `GithubLastError`
   e no log `orbita/github-sync.log` (dentro da pasta de dados).

Se o `remote origin` já existir no workspace (pasta vinculada, por exemplo),
o Orbita **não altera o remote** no auto-publish: registra o que encontrou (só marca
`GithubPrivate=true` se confirmar no GitHub que o repo é privado; se for público, bloqueia)
e deixa o push para o sync manual.

### 3. Retentar manualmente
- Endpoint: `POST /api/projects/{id}/github-sync` — retenta a publicação ou o push
  do projeto (funciona mesmo com `ORBITA_GITHUB_SYNC=0`). Se o `origin` já existir
  (por exemplo, após uma falha no push), valida antes no GitHub se o repo é privado
  e tenta o push novamente; se for público ou não for possível confirmar privacidade, aborta.
- O status do GitHub de cada projeto aparece em `GET /api/state`
  (dentro de cada projeto) e o último status da abertura em `state.github`.
- Compatibilidade com exclusão de projeto e chat (`0.3.18`):
  - Se um projeto for excluído (`DELETE /api/projects/{id}`) durante um sync em andamento,
    o resultado do sync não recria `projeto.json`.
  - Excluir uma missão (`DELETE /api/missions/{id}`) remove apenas a branch da missão
    (`orbita/<id>`) e preserva eventuais branches de backup `orbita/local-*`.

## Sync seguro na abertura (anti-embolo)

Na abertura, antes de abrir o navegador, o Orbita verifica atualização
**somente com `fetch`** — nunca pull automático cego. Vale para o próprio
repo Orbita-Studio (quando há checkout local) e para cada workspace de
projeto que seja um repo Git.

### Regra central: com sujeira, não mexe em nada
Se o working tree estiver sujo, o Orbita **NÃO** faz merge, **NÃO** faz
pull e **NÃO** dá stash automático. Sujo, aqui, é qualquer um destes:
- arquivo modificado, novo ou deletado (`git status --porcelain`);
- stash presente (`git stash list`);
- merge, rebase, cherry-pick, revert (`REVERT_HEAD`) ou bisect (`BISECT_LOG`) em andamento;
- lock de outra operação Git (`index.lock`);
- worktree de missão ativa (`git worktree list` com worktree vinculada —
  é o caso normal quando há missão em andamento);
- qualquer falha em `git status`, `git stash list`, `git worktree list` ou `git rev-parse`
  (modo **fail-closed**: aborta sem merge).

Nesse caso ele:
1. Cria uma branch de backup `orbita/local-<yyyyMMdd-HHmm>` apontando
   para o commit `HEAD` atual (marca o ponto do histórico; **alterações não
   commitadas não entram na branch e permanecem apenas no working tree**);
2. Registra no log `orbita/github-sync.log`;
3. Expõe o aviso em `GET /api/state` (`github.startup`, status
   `dirty-backup`), e segue a abertura normalmente.

Antes de aplicar `git merge --ff-only @{u}`, a checagem de limpeza e do `HEAD`
é reexecutada imediatamente antes do merge. Se `git rev-list` falhar, o status
reportado é `unknown` (nunca `up-to-date`).

Ou seja: você edita o arquivo pela sua IA no PC, abre o Orbita, e a sua
edição continua lá — nada é sobrescrito, nada some.

### Quando está limpo
- **Atrás do remote e limpo** → só fast-forward
  (`git merge --ff-only @{u}`). Sem merge de verdade, sem conflito.
- **À frente do remote** → não envia nada, só avisa (`ahead`).
- **Divergiu (local e remote andaram)** → não mescla: cria branch de
  backup e avisa (`diverged`). Você resolve manualmente.
- **Sem remote, sem rede ou timeout** → não trava a abertura: loga e segue
  (`no-network` / `no-upstream` / `timeout`), sem interromper a verificação dos demais repositórios.

## Variáveis de ambiente

| Variável | Padrão | Efeito |
|---|---|---|
| `ORBITA_GITHUB_SYNC` | ligado | `0` desliga só o auto-publish de projeto novo. O sync manual continua funcionando. |
| `ORBITA_AUTO_UPDATE` | ligado | `0` desliga só a verificação de atualização na abertura. |
| `ORBITA_GITHUB_TOKEN` | — | Token do GitHub (classic ou fine-grained com `repo`) usado só no fallback via API. Nunca vai para log, erro ou `projeto.json`. Prefira `gh auth login`. |
| `ORBITA_REPO_PATH` | — | Caminho do checkout do Orbita-Studio, quando o app não roda de dentro do repo. |

## Log

Toda publicação, falha e verificação de abertura vai para
`orbita/github-sync.log` dentro da pasta de dados
(`CENTRAL_DATA` ou `%LOCALAPPDATA%\CentralProducao\dados\orbita\`).
O log nunca contém token.

## Como testar no Windows

Pré-requisitos: Git instalado, `gh` instalado e autenticado
(`gh auth login` e `gh auth status` mostrando a conta), Orbita rodando
a partir desta branch.

### 1. Criar projeto e ver o repo privado
1. No Orbita, crie um projeto chamado, por exemplo, `Teste Auto Publish`.
2. Abra `https://github.com/<seu-usuario>/teste-auto-publish` no navegador:
   o repo deve existir e mostrar **Private**.
3. Em `projeto.json` do projeto, confira `GithubRepo`,
   `GithubPrivate: true` e `GithubPendingSync: false`.
4. Confira o log em `orbita/github-sync.log`.

### 2. Sem gh/token, não trava
1. Feche o Orbita, renomeie temporariamente o `gh` do PATH
   (ou rode com `ORBITA_GITHUB_TOKEN` vazio e `gh` deslogado) e crie
   um projeto.
2. O projeto deve ser criado normalmente, com
   `GithubPendingSync: true` e o motivo em `GithubLastError`.
3. Restaure o `gh`, chame `POST /api/projects/{id}/github-sync`
   (ou recrie o teste pelo endpoint) e confira que o repo aparece.

### 3. Editar local e abrir o Orbita sem perder a edição
1. Com o Orbita fechado, edite um arquivo no checkout do Orbita-Studio
   (ex.: acrescente uma linha no `README.md`) e **não** commite.
2. Abra o Orbita.
3. Confira em `GET /api/state` → `github.startup` o status
   `dirty-backup` com a branch `orbita/local-<data-hora>`.
4. Confira que a sua edição continua no arquivo e que existe a branch
   de backup (`git branch --list "orbita/local-*"`).
5. Faça commit da edição e abra o Orbita de novo: com o tree limpo,
   se houver commit novo no remote, ele aplica fast-forward.

### 4. Testes automatizados
```powershell
dotnet run --project tests/Orbita.Tests
```
Os testes incluem: slugify, compatibilidade de `projeto.json` antigo,
criação com sync desligado, e o anti-embolo (repo sujo cria backup e
não faz merge; repo limpo atrás do remote faz fast-forward).

## O que NÃO faz (nesta versão)
- Não muda a visibilidade do repo Orbita-Studio (continua público).
- Não faz push automático de projeto existente — só de projeto novo
  e do retry manual.
- Não resolve conflito nem faz merge de divergência — avisa e deixa
  para você resolver.
- Não publica nada sem `gh` autenticado ou token: sem credencial,
  fica pendente.
