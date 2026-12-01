import type { Face, FacePart, Opening } from './pageCurl'
import type { Spread } from './useSpreads'

const BLANK = 'data:image/svg+xml,%3Csvg xmlns="http://www.w3.org/2000/svg" width="600" height="850"%3E%3Cpath fill="%23f7f4ec" d="M0 0h600v850H0z"/%3E%3C/svg%3E'

/** Real page indexes never move: the two blank resources and back cover follow the archive. */
export function bookSpreads(contentPages: number, totalPages: number, wide: Readonly<Record<number, boolean>>, double: boolean): Spread[] {
  if (contentPages === 0) return []
  const bound = totalPages === contentPages + 3
  const spreads: Spread[] = [[0]]
  let firstWide = 1
  while (firstWide < contentPages && !wide[firstWide]) firstWide++
  const openingPad = bound && firstWide < contentPages && (double ? firstWide % 2 === 1 : firstWide === 1)
  let i = 1
  if (openingPad) spreads.push([contentPages])
  if (!openingPad && i < contentPages && !wide[i]) spreads.push([i++])
  while (i < contentPages) {
    if (double && wide[i - 1] && !wide[i]) {
      let nextWide = i
      while (nextWide < contentPages && !wide[nextWide]) nextWide++
      if (nextWide < contentPages && (nextWide - i) % 2 === 1) spreads.push([i++])
      if (i >= contentPages) break
    }
    if (double && !wide[i] && i + 1 < contentPages && !wide[i + 1]) spreads.push([i++, i++])
    else spreads.push([i++])
  }
  if (bound) {
    const last = spreads[spreads.length - 1]!
    const insideBack = contentPages + 1
    if (double && last.length === 1 && last[0]! > 1 && last[0]! < contentPages && !wide[last[0]!]) last.push(insideBack)
    else spreads.push([insideBack])
    spreads.push([contentPages + 2])
  }
  return spreads
}

/** A synthetic opening blank is still the start of the chapter, never completed content. */
export function contentPage(page: number, contentPages: number): number {
  return page === contentPages ? 0 : Math.max(0, Math.min(page, contentPages - 1))
}

const NO_HIDDEN: ReadonlySet<number> = new Set()

export function bookFaces(
  urls: string[],
  wide: Readonly<Record<number, boolean>>,
  mirror: boolean,
  double: boolean,
  contentPages: number,
  // Pieces drawn inside the page before them (joined halves, strips): never a face of their own.
  hidden: ReadonlySet<number> = NO_HIDDEN,
) {
  const after = (page: number) => {
    let next = page + 1
    while (hidden.has(next)) next++
    return next
  }
  const before = (page: number) => {
    let previous = page - 1
    while (hidden.has(previous)) previous--
    return previous
  }
  const bound = urls.length === contentPages + 3
  const backCover = bound ? contentPages + 2 : -1
  const insideBack = bound ? contentPages + 1 : -1
  const near: FacePart = mirror ? 'right' : 'left'
  const far: FacePart = mirror ? 'left' : 'right'
  const faceOf = (page: number, part: FacePart = 'whole'): Face | null =>
    urls[page]
      ? { page, src: urls[page]!, part, mirrored: false, cover: page === 0 || page === backCover || page === insideBack, outside: page === 0 || page === backCover }
      : null
  // The front blank is toned to the first page, the back one to the last (backCover.ts).
  const blank = (cover: boolean, end: 'front' | 'back' = 'front'): Face => ({
    page: -1,
    src: bound ? urls[end === 'front' ? contentPages : insideBack]! : BLANK,
    part: 'whole',
    mirrored: false,
    cover,
    outside: false,
  })
  const backOf = (face: Face): Face | null => {
    if (face.page === 0) return blank(true)
    if (face.page === insideBack) return faceOf(backCover)
    if (bound && face.page < contentPages && after(face.page) >= contentPages) return blank(false, 'back')
    const next = face.page === contentPages ? 1 : after(face.page)
    if (wide[next]) return faceOf(next, near)
    return { ...face, mirrored: !face.mirrored }
  }
  const opening = (pages: Spread): Opening => {
    const first = pages[0]!
    if (first === 0) return { left: null, right: faceOf(0) }
    if (first === backCover) return { left: faceOf(first), right: null }
    if (pages.length === 2) return { left: faceOf(first), right: faceOf(pages[1]!) }
    if (first < contentPages && wide[first]) return { left: faceOf(first, near), right: faceOf(first, far) }
    if (first === 1 || first === contentPages || first === insideBack || (double && wide[before(first)])) {
      return { left: blank(first === 1 || first === contentPages || contentPages === 1), right: faceOf(first) }
    }
    if (double) return { left: faceOf(first), right: blank(false, 'back') }
    const previous = before(first)
    const behind = faceOf(previous, wide[previous] ? far : 'whole')
    return { left: behind && backOf(behind), right: faceOf(first) }
  }
  return { faceOf, backOf, opening, backCover }
}
