/** Read the asset digest from GitHub's expanded-assets fragment only. */
export function readExpandedAssetDigest(html: string, assetPath: string): string {
  // Scan tags, consuming quoted attributes, comments and raw-text elements as units.
  const tags = /<!--[\s\S]*?(?:-->|$)|<(script|style|textarea|title)(?=[\s/>])(?:"[^"]*"|'[^']*'|[^'"<>])*?>[\s\S]*?(?:<\/\1\s*>|$)|<(\/?)([a-z][\w:-]*)(?=[\s/>])((?:"[^"]*"|'[^']*'|[^'"<>])*)>/gi
  let templateDepth = 0
  let row: { links: number; digests: string[] } | undefined
  let match: string | undefined
  for (const [, , closing, name, attributes = ''] of html.matchAll(tags)) {
    const tag = name?.toLowerCase()
    if (tag === 'template') {
      templateDepth += closing ? -1 : 1
      if (templateDepth < 0) throw new Error('Invalid release assets template')
    } else if (templateDepth === 0 && tag === 'li') {
      if (!closing) {
        if (row) throw new Error('Nested release asset row')
        row = { links: 0, digests: [] }
      } else {
        if (row?.links) {
          if (match || row.links !== 1 || row.digests.length !== 1) throw new Error('Ambiguous installer asset')
          match = readSha256(row.digests[0])
          if (!match) throw new Error('Invalid installer asset digest')
        }
        row = undefined
      }
    } else if (!closing && row && tag === 'a') {
      const urls = readAttributes(attributes, 'href')
      if (urls.includes(assetPath)) {
        if (urls.length !== 1) throw new Error('Ambiguous installer asset URL')
        row.links++
      }
    } else if (!closing && row && tag === 'clipboard-copy') {
      const values = readAttributes(attributes, 'value')
      // Count malformed elements too, so a matching row cannot use an ambiguous digest.
      row.digests.push(values.length === 1 ? (values[0] ?? '') : '')
    }
  }
  if (!match || row?.links || templateDepth !== 0) throw new Error('Missing verified installer asset')
  return match
}

export function readSha256(digest: unknown): string | undefined {
  if (typeof digest === 'string' && digest.length === 71 && /^sha256:[a-f\d]{64}$/i.test(digest)) {
    return digest.slice(7).toLowerCase()
  }
}

function readAttributes(attributes: string, name: string): string[] {
  const values: string[] = []
  const pattern = /([^\s"'<>/=]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'`=<>]+)))?/g
  for (const [, key, doubleQuoted, singleQuoted, unquoted] of attributes.matchAll(pattern)) {
    if (key?.toLowerCase() === name) values.push(doubleQuoted ?? singleQuoted ?? unquoted ?? '')
  }
  return values
}
