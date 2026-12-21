#!/usr/bin/env bash
# Publica o catálogo dos packs prontos (um arquivo JSON) na release "catalogo-packs".
# O app baixa esse arquivo como um download comum, sem passar pelo limite da API do GitHub.
# Formato: lista de releases "packs-*" com tag_name, name e os arquivos .faunapack (name, browser_download_url, size),
# o mesmo que a API devolve, para o app usar o mesmo leitor.
set -euo pipefail

repo="${GITHUB_REPOSITORY:?}"
mkdir -p catalogo

listar() {
  gh api --paginate "repos/${repo}/releases?per_page=100" --jq '.[]
    | select((.tag_name | startswith("packs-")) and (.draft | not) and (.prerelease | not))
    | {tag_name, name, draft, prerelease,
       assets: [.assets[] | select(.name | endswith(".faunapack")) | {name, browser_download_url, size}]}' \
    | jq -s '[.[] | select(.assets | length > 0)]'
}

if ! gh release view catalogo-packs -R "$repo" >/dev/null 2>&1; then
  gh release create catalogo-packs -R "$repo" \
    --title "Catálogo de packs" \
    --notes "Arquivo catalogo.json atualizado automaticamente. É lido pelo app para achar o pack do seu estado. Não apague."
fi

# Vários estados podem terminar quase juntos (geração de TODOS): depois de enviar, confere se nenhuma release nova
# apareceu no meio e repete até o catálogo bater com a lista atual.
for tentativa in 1 2 3 4 5; do
  listar > catalogo/catalogo.json
  echo "Catálogo com $(jq length catalogo/catalogo.json) releases de packs (tentativa $tentativa)."
  gh release upload catalogo-packs catalogo/catalogo.json -R "$repo" --clobber
  sleep 20
  if [ "$(listar | jq -S -c 'map(.tag_name) | sort')" = "$(jq -S -c 'map(.tag_name) | sort' catalogo/catalogo.json)" ]; then
    exit 0
  fi
done
