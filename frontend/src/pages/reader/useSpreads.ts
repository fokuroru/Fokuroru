import { useCallback, useEffect, useMemo, useState } from 'react'
import { bookSpreads } from './bookLayout'
import { isSpreadShape, isStripShape } from './pageShape'

/**
 * Page aspect ratios, measured in the browser as images load.
 *
 * Deliberately client-side: the manifest carries no dimensions, because probing every page
 * server-side means decoding the whole archive just to open a chapter. The reader needs the
 * ratio only to decide whether a page is a two-page spread, and by then the image is loading
 * anyway.
 */
export function usePageAspects(urls: string[]) {
  const [sizes, setSizes] = useState<Record<number, [number, number]>>({})
  const [strip, setStrip] = useState<Record<number, boolean>>({})
  // Width over height of the tallest single page seen, the shape short pages are evened out to.
  const [sheetAspect, setSheetAspect] = useState<number | null>(null)

  useEffect(() => {
    setSizes({})
    setStrip({})
    setSheetAspect(null)
  }, [urls])

  const measure = useCallback((index: number, image: HTMLImageElement) => {
    if (!image.naturalWidth || !image.naturalHeight) return
    const { naturalWidth: w, naturalHeight: h } = image
    setSizes((current) => (current[index]?.[0] === w && current[index]?.[1] === h ? current : { ...current, [index]: [w, h] }))
    const isStrip = isStripShape(image.naturalWidth, image.naturalHeight)
    setStrip((current) => (current[index] === isStrip ? current : { ...current, [index]: isStrip }))
    const aspect = image.naturalWidth / image.naturalHeight
    // Webtoon slices are far taller than any page; evening a chapter out to one would squash it.
    if (aspect >= MIN_SHEET_ASPECT && aspect <= 1) {
      setSheetAspect((current) => (current === null || aspect < current ? aspect : current))
    }
  }, [])

  const wide = useMemo(() => {
    const shaped = Object.entries(sizes).filter(([, [w, h]]) => isSpreadShape(w, h))
    // Slices of one long strip share a width but differ in height; printed spreads share both.
    const byWidth = new Map<number, number[]>()
    for (const [, [w, h]] of shaped) byWidth.set(w, [...(byWidth.get(w) ?? []), h])
    // A wide page is a spread only while wide pages are the exception; a chapter of mostly wide
    // pages is landscape, not a run of spreads.
    const mostlyWide = shaped.length * 2 >= Object.keys(sizes).length
    const sliced = (w: number) => {
      if (mostlyWide) return true
      const hs = byWidth.get(w) ?? []
      return new Set(hs).size >= 2
    }
    return Object.fromEntries(Object.entries(sizes).map(([i, [w, h]]) => [i, isSpreadShape(w, h) && !sliced(w)]))
  }, [sizes])

  return { wide, strip, measure, sheetAspect }
}

export type Spread = number[]

/** Each page followed by the strips measured under it: [page, strip, ...]. Strips never lead a group. */
export function stripGroups(strip: Record<number, boolean>, pageCount: number): number[][] {
  const groups: number[][] = []
  for (let i = 1; i < pageCount; i++) {
    if (!strip[i]) continue
    const last = groups[groups.length - 1]
    if (last && last[last.length - 1] === i - 1) last.push(i)
    else groups.push([i - 1, i])
  }
  return groups
}

const MIN_SHEET_ASPECT = 0.45
const NO_GROUPS: number[][] = []

/**
 * Groups pages into what is shown at once in double-page mode.
 *
 * The first page stands alone (covers are single, and pairing from index 0 puts every
 * subsequent spread out of phase). A page measured as wider than it is tall is a printed
 * two-page spread and also stands alone. Pages not measured yet are assumed portrait, so the
 * layout settles as images arrive rather than blocking on them.
 */
export function useSpreads(
  pageCount: number,
  wide: Record<number, boolean>,
  enabled: boolean,
  contentPages?: number,
  groups: number[][] = NO_GROUPS,
): Spread[] {
  return useMemo(() => {
    if (contentPages !== undefined) {
      if (groups.length === 0) return bookSpreads(contentPages, pageCount, wide, enabled)
      // Lay the book out without the strips, so stitched pages pair like any others, then put
      // each strip back after the page it sits under.
      const strips = new Set(groups.flatMap((group) => group.slice(1)))
      const kept = Array.from({ length: contentPages }, (_, i) => i).filter((i) => !strips.has(i))
      const real = (k: number) => (k < kept.length ? kept[k]! : k - kept.length + contentPages)
      const compactWide: Record<number, boolean> = {}
      kept.forEach((page, k) => {
        if (wide[page]) compactWide[k] = true
      })
      const under = new Map(groups.map((group) => [group[0]!, group.slice(1)]))
      return bookSpreads(kept.length, kept.length + pageCount - contentPages, compactWide, enabled).map((spread) =>
        spread.flatMap((k) => {
          const page = real(k)
          return [page, ...(under.get(page) ?? [])]
        }),
      )
    }
    if (!enabled) {
      return Array.from({ length: pageCount }, (_, i) => [i])
    }

    const spreads: Spread[] = []
    let i = 0
    while (i < pageCount) {
      if (i === 0 || wide[i]) {
        spreads.push([i])
        i += 1
        continue
      }
      if (i + 1 < pageCount && !wide[i + 1]) {
        spreads.push([i, i + 1])
        i += 2
        continue
      }
      spreads.push([i])
      i += 1
    }
    return spreads
  }, [pageCount, wide, enabled, contentPages, groups])
}

/** The spread containing a page, and the first page of a spread. */
export function spreadIndexOf(spreads: Spread[], page: number): number {
  const at = spreads.findIndex((s) => s.includes(page))
  return at < 0 ? 0 : at
}
