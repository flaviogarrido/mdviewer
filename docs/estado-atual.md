# Estado atual do projeto

> Fotografia em **2026-11-28**. Atualize este arquivo ao fim de cada sessão de trabalho relevante. As regras permanentes ficam no [CLAUDE.md](../CLAUDE.md).

## Onde paramos

- `main` em `9950a3f`: PR #4 mergeado (CLAUDE.md e este arquivo, correções de janela/links, README e CI, convenção `dist/` e a página Status do Reversa, feature 017).
- Branch `feature/reversa-flow-export` (a partir de `feature/reversa-status`): exportação do Flow em ZIP (feature 018). PR #5 para `main`.
- Build Release com `-warnaserror` passa sem warnings. **290 testes passando** (`dotnet test MDViewer.slnx -c Release`).
- Convenção `dist/`: `dotnet publish MDViewer/MDViewer.csproj -c Release` (sem profile) grava em `dist/` na raiz, ignorada pelo git. O profile `SingleFile` (CI e releases) continua em `MDViewer/bin/publish/`.

## O que o app faz hoje

| Área | Comportamento |
|---|---|
| Início | A janela abre centralizada na área útil do monitor sob o cursor, reduzida para caber nela (antes passava da borda em telas com menos de 900 DIPs de altura). Sem diálogo. Reabre a última pasta e o último arquivo. Sem nada a restaurar, mostra a página de boas-vindas. Uma pasta ou arquivo na linha de comando tem prioridade: um arquivo dentro da última pasta mantém essa pasta; fora dela, abre a pasta do próprio arquivo. |
| Pasta | File > Open Folder (`Ctrl+O`). A árvore é montada do zero e abre o 1º arquivo dela. `F5` / ⟳ atualiza a árvore. Também é possível arrastar uma pasta ou arquivo para a janela ou para o documento. |
| Arquivo avulso | File > Open File (`Ctrl+Shift+O`). Um arquivo fora da raiz entra na seção sintética **"Open files"** da árvore. |
| Painel | Fica à direita por padrão. **⇄** troca o lado e a divisória ajusta a largura (lado e largura são persistidos). |
| Navegação | Links entre `.md` abrem no viewer. Back com `Alt+←` (histórico limpo ao trocar de pasta). URL abre no navegador. Arquivo local não-Markdown pede confirmação. |
| Recarga | Um watcher no arquivo aberto re-renderiza e preserva a rolagem. Um arquivo apagado ou renomeado leva ao placeholder "No file selected". |
| Visual | Zoom de 25–500% (`Ctrl +/-/0`). Fullscreen `F11` (`Esc` sai; só layout, não é persistido). Tema Light/Dark/System pelo seletor da toolbar; a UI WPF, a barra de título e a página seguem o tema. |
| Open in Browser | `Ctrl+Shift+B`: grava o render em `%TEMP%\MDViewer_Browser` e abre no navegador padrão. |
| Reversa | Pasta com `.reversa/state.json` ganha as visões **Files / Skills / Flow** e as páginas **Status / Map**. Status (feature 017) mostra o `state.json` organizado: situação geral, KPIs, pipeline das 5 fases, checkpoints por agente com os arquivos (abrem no viewer; pastas, padrões e ausentes sinalizados), módulos, configuração e instalação; chaves desconhecidas aparecem em "Other values". Além disso, Flow tem Prev/Next (`Alt+PgUp/PgDn`) e um rodapé na página; Map mostra os 8 cenários com os comandos. Há também um guia "onde estou / próximo comando" com botão Copy, e Archive/Restore da extração em `_reversa_archive/`. "Export flow as ZIP" (menu ⋯, feature 018) gera `docs/NN-etapa/...` com os `.md` originais, `assets/` (mermaid e imagens referenciadas dentro da pasta) e um `index.html` offline (árvore, busca, anterior/próximo, tema); links entre documentos exportados viram rotas `#/caminho[::âncora]` e os demais links locais ficam marcados como "not included". As tabelas estão fixas para **Reversa 1.3.6**. |
| Removido | Impressão, export PDF/HTML e associação de arquivo `.md`. Na inicialização, o app remove do registro o que versões antigas deixaram. |

## Histórico recente (mais novo primeiro)

| Commit/PR | Entrega |
|---|---|
| PR #3 `bab74fb` | Fullscreen (feature 015) e Open in Browser (feature 016) |
| PR #2 `d47977d`, `3a9f00f`, `ecf44f2`, `737fb63` | Visões Skills/Flow alinhadas ao mapa (014), página Map (013), guia Reversa (012), Archive/Restore (011) |
| PR #1 `56c7f77`, `100cfd4`, `25b8f6d` | Visão Reversa (010). Extração do `FolderViewModel`. Passe de qualidade: CSP com nonce, Mermaid `strict`, temas para menus, tooltips e scrollbars, versões de pacote fixas, projeto de testes e job de testes no CI |
| `5de3941` | Suporte a pastas: treeview, última pasta/arquivo, Open Folder |
| anteriores | Export unificado, navegação por links, rolagem preservada na recarga, correção de imagens relativas |

Os números de feature (001, 005, 010–018) e as siglas D-xx/RN-xx vêm dos artefatos Reversa do próprio projeto (`_reversa_forward/`, `_reversa_sdd/`...). Esses artefatos estão no `.gitignore` e **não estavam no disco** nesta data.

## Pendências e ideias conhecidas

- [ ] O `MainWindow.xaml.cs` continua grande (~1700 linhas). Candidatos a extração: mapa Reversa, archive e layout/fullscreen.
- [ ] **Segurança, despriorizado (corrigir só com pedido explícito do usuário): escape da âncora.** No handler de `render-complete`, a âncora entra numa string JS com `Replace("'", "\\'")`, que não escapa a barra invertida. Como o HTML bruto do Markdown está liberado, um `<a href="outro.md#\';código;//">` fecha a string e roda JS via `ExecuteScriptAsync`, que não passa pelo CSP. Abrir arquivos não-Markdown continua pedindo confirmação. Correção: montar com `JsonSerializer.Serialize(anchor)` e acrescentar o caso em `testdata/seguranca/`. Por isso o `DocumentLink` **não decodifica a âncora** (`%5C` viraria `\`, e um link Markdown comum passaria a explorar a falha). Âncoras com caracteres codificados (ex.: acentos) só vão funcionar depois dessa correção.
- [ ] **Guia diz "Discovery in progress" com as 5 fases concluídas** (ex.: ElektroCar). O `ReversaGuideService` considera tarefa `[ ]` aberta no `plan.md` como extração inacabada, inclusive as da seção opcional "Agentes Independentes". A página Status mostra "Discovery complete" (pelo `state.json`) e rotula o bloco do guia como "Guide suggestion". Decidir se o guia deve ignorar essa seção.
- [ ] A árvore não se atualiza sozinha quando arquivos são criados ou apagados na pasta (só via `F5`).

## Ambiente desta máquina

- O restore do NuGet falha com 401 por causa de um feed privado. Veja o contorno em [CLAUDE.md](../CLAUDE.md#comandos).
- Windows 11, SDK .NET 10.0.404, VS Code com a extensão C#, que às vezes trava o `MainWindow.g.cs`. Nesse caso, basta repetir o build.
