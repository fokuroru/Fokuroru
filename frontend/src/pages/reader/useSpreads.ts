import { useCallback, useEffect, useMemo, useState } from 'react'
import { bookSpreads } from './bookLayout'
import { isPagePair, isSpreadShape, isStripShape } from './pageShape'
import { isStitched } from './stitchPages'

/**
 * Page aspect ratios, measured in the browser as images load.
 *
 * Deliberately client-side: the manifest carries no dimensions, because probing every page
 * server-side means decoding the whole archive just to open a chapter. The reader needs the
 * ratio only to decide whether a page is a two-page spread, and by then the image is loading
 * anyway.
 */
export function usePageAspects(urls: string[], probe: boolean) {
  const [sizes, setSizes] = useState<Record<number, [number, number]>>({})

  useEffect(() => {
    setSizes({})
  }, [urls])

  const measure = useCallback((index: number, image: HTMLImageElement) => {
    // A stitched copy is not the page's own size; measuring it would undo the join that made it.
    if (!image.naturalWidth || !image.naturalHeight || isStitched(image.src)) return
    const { naturalWidth: w, naturalHeight: h } = image
    setSizes((current) => (current[index]?.[0] === w && current[index]?.[1] === h ? current : { ...current, [index]: [w, h] }))
  }, [])

  const strip = useMemo(() => joinsPrevious(sizes), [sizes])
  const wide = useMemo(() => {
    // A joined page counts once, as the portrait page it is; its pieces are never spreads.
    const pages = Object.entries(sizes).filter(([i]) => !strip[Number(i)])
    const whole = pages.filter(([i]) => !strip[Number(i) + 1])
    const shaped = whole.filter(([, [w, h]]) => isSpreadShape(w, h))
    // Slices of one long strip share a width but differ in height; printed spreads share both.
    const byWidth = new Map<number, number[]>()
    for (const [, [w, h]] of shaped) byWidth.set(w, [...(byWidth.get(w) ?? []), h])
    // A wide page is a spread only while wide pages are the exception; a chapter of mostly wide
    // pages is landscape, not a run of spreads.
    const mostlyWide = shaped.length * 2 >= pages.length
    const sliced = (w: number) => {
      if (mostlyWide) return true
      const hs = byWidth.get(w) ?? []
      return new Set(hs).size >= 2
    }
    return Object.fromEntries(whole.map(([i, [w, h]]) => [i, isSpreadShape(w, h) && !sliced(w)]))
  }, [sizes, strip])
  // Width over height of the tallest single page seen, the shape short pages are evened out to.
  const sheetAspect = useMemo(() => tallestSheet(sizes, strip), [sizes, strip])

  // Whether pages join decides what a page looks like, so every page's size is read from its
  // header before the book is shown; the download stops once the size is known.
  const [settled, setSettled] = useState(false)
  useEffect(() => {
    setSettled(!probe)
    if (!probe) return
    const probes = urls.map((src) => {
      const image = new Image()
      image.src = src
      return image
    })
    const started = Date.now()
    const timer = setInterval(() => {
      let pending = false
      probes.forEach((image, index) => {
        if (!image.src) return
        if (image.naturalWidth) {
          measure(index, image)
          if (!image.complete) image.src = ''
        } else if (!image.complete) pending = true
      })
      if (!pending || Date.now() - started > PROBE_DEADLINE_MS) {
        clearInterval(timer)
        setSettled(true)
      }
    }, 50)
    return () => {
      clearInterval(timer)
      probes.forEach((image) => (image.src = ''))
    }
  }, [probe, urls, measure])

  return { wide, strip, measure, sheetAspect, settled }
}

/**
 * Pages that belong under the one before: a strip sliced off a tall image, or the second half of a
 * print page a source cut in two (see isPagePair). A half never takes a third piece.
 */
export function joinsPrevious(sizes: Record<number, [number, number]>): Record<number, boolean> {
  const joins: Record<number, boolean> = {}
  for (const key of Object.keys(sizes)) {
    const i = Number(key)
    const [w, h] = sizes[i]!
    const above = sizes[i - 1]
    if (isStripShape(w, h)) joins[i] = i > 0
    else if (above && !joins[i - 1] && isPagePair(above, [w, h]) && runStart(sizes, i - 1, w) % 2 === (i - 1) % 2) joins[i] = true
  }
  return joins
}

// First piece of the run of short same-width pieces ending at `last`, so halves pair from their
// real start. A run whose start is not measured yet gives -1, which never matches a parity.
function runStart(sizes: Record<number, [number, number]>, last: number, width: number): number {
  let i = last
  while (i > 0) {
    const before = sizes[i - 1]
    if (!before) return -1
    if (before[0] !== width || before[1] >= width) break
    i--
  }
  return i
}

/** The narrowest page shape in the chapter, measuring joined pages as joined, not as their pieces. */
export function tallestSheet(sizes: Record<number, [number, number]>, joins: Record<number, boolean>): number | null {
  let best: number | null = null
  const counts = new Map<number, number>()
  for (const key of Object.keys(sizes)) {
    const i = Number(key)
    if (joins[i]) continue
    const [w, h] = sizes[i]!
    let height = h
    for (let next = i + 1; joins[next] && sizes[next]; next++) height += (sizes[next]![1] * w) / sizes[next]![0]
    const aspect = w / height
    // Webtoon slices are far taller than any page; evening a chapter out to one would squash it.
    if (aspect < MIN_SHEET_ASPECT || aspect > 1) continue
    if (best === null || aspect < best) best = aspect
    counts.set(aspect, (counts.get(aspect) ?? 0) + 1)
  }
  // When most pages share one shape, that is the sheet: one odd narrow page (a credits page with a
  // strip joined under it) must not squash every other page to its shape.
  const total = [...counts.values()].reduce((a, b) => a + b, 0)
  for (const [aspect, n] of counts) if (n * 2 > total) return aspect
  return best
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
const PROBE_DEADLINE_MS = 4000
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
