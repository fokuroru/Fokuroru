import { useCallback, useEffect, useRef, useState, type CSSProperties } from 'react'
import { api } from '../../api/client'
import type { PrefsSource, ReaderManifest, ResolvedReaderPrefs } from '../../api/reader'
import type { QualityTierName } from '../../api/upgrades'
import { useReadingProfiles, type ReadingProfile } from '../../api/readingProfiles'

/** `auto` uses spreads on desktop and near-square unfolded windows, and one page on phones. */
export type ReaderMode = 'auto' | 'paged' | 'double' | 'vertical'
export type ReaderDirection = 'ltr' | 'rtl'
export type ReaderFit = 'width' | 'height' | 'screen' | 'original'
/** Which way "next" moves. `auto` is vertical in continuous mode, horizontal otherwise. */
export type ReaderNavigation = 'auto' | 'horizontal' | 'vertical'
export type ReaderFilter = 'none' | 'grayscale' | 'sepia' | 'invert'
export type ReaderSplitWide = 'off' | 'split' | 'rotate'
export type ReaderEnhance = 'off' | 'auto' | 'always'
export type EnhanceMethod =
  | 'a4k-s'
  | 'a4k-m'
  | 'a4k-a'
  | 'server:span-s'
  | 'server:realesrgan-av3'
export type EnhanceFallback = 'a4k-s' | 'a4k-m' | 'a4k-a' | 'off'
export type ReaderPageAlign = 'center' | 'left' | 'right'
export type ReaderEvenPages = 'stretch' | 'enlarge' | 'off'

export interface ReaderPrefs {
  mode: ReaderMode
  direction: ReaderDirection
  fit: ReaderFit
  /** Gap between pages in continuous mode, in px. */
  pageGap: number
  /** How many pages ahead to warm the browser cache with. */
  preload: number
  tapZones: boolean
  showPageNumber: boolean
  /** Split a double-width page into two in single-page mode. */
  splitWidePages: boolean
  autoNextChapter: boolean
  /** Flash the chapter name over the page on entering it. */
  chapterBanner: boolean
  background: string
  /**
   * Zoom in percent on top of the fit. 1:1 scales the image's own size; the other fits scale the
   * box they fit to, so fit-width at 60% makes a webtoon strip 60% of the screen wide.
   */
  scale: number
  navigation: ReaderNavigation
  /** Animate vertical navigation's screen-sized steps instead of jumping. */
  smoothScroll: boolean
  /** In Continuous, screen turns stop at the gaps between panels. */
  adaptiveScroll: boolean
  /** Leave out the credit and notice pages that repeat at the start or end of chapters. */
  hideCredits: boolean
  /** Percent the page images are dimmed by; 0 leaves them untouched. */
  dim: number
  filter: ReaderFilter
  /** Hold a screen wake lock while reading, where the browser offers one. */
  keepAwake: boolean
  /** Single-page mode only: show a wide page whole, as two halves in reading order, or turned a quarter. */
  splitWide: ReaderSplitWide
  /** Trim uniform white or black margins, in the paged layouts only. */
  cropBorders: boolean
  /** Open a chapter of very tall pages in continuous mode. The server fills it per layer: on for the defaults, off for a profile or override that never set it. */
  autoWebtoon: boolean
  /** Sharpen soft pages: never, only when a page is shown larger than its source or looks blurry, or always. */
  enhance: ReaderEnhance
  /** Browser shader preset (`a4k-*`) or a model on the server (`server:*`). */
  enhanceMethod: EnhanceMethod
  /** The browser preset a server method shows until its upscale is ready, or `off` for the plain page. */
  enhanceFallback: EnhanceFallback
  /** Chapters whose file has one of these quality tiers are never enhanced. */
  enhanceSkipTiers: QualityTierName[]
  /** Where a single page sits in the paged layouts; a blank facing page fills the spine side. */
  pageAlign: ReaderPageAlign
  /** Pages shorter than the chapter's tallest: stretched to its shape, enlarged and cropped, or left alone. */
  evenPages: ReaderEvenPages
}

/** Whether "next" scrolls down rather than turning a page sideways. */
export function navigatesVertically(prefs: Pick<ReaderPrefs, 'navigation' | 'mode'>): boolean {
  return prefs.navigation === 'vertical' || (prefs.navigation === 'auto' && prefs.mode === 'vertical')
}

/**
 * How big one page is drawn: the fit's box scaled by the zoom. `double` halves the width box so a
 * spread's two pages share it. Past 100% a page may outgrow the viewport, which is what lets the
 * reader pan around a zoomed page.
 */
export function pageSizeStyle(
  fit: ReaderFit,
  scale: number,
  double = false,
): CSSProperties | undefined {
  if (scale === 100) return undefined
  if (fit === 'original') return { zoom: scale / 100 }
  const across = double ? scale / 2 : scale
  const grow = scale > 100 ? { maxWidth: 'none' } : { maxWidth: `${across}%` }
  switch (fit) {
    case 'width':
      return { ...grow, width: `${across}%` }
    case 'height':
      return { ...grow, maxHeight: `${scale}dvh` }
    case 'screen':
      return { ...grow, maxHeight: `${scale}dvh`, maxWidth: `${across}%` }
  }
}

/** 1:1 can go to 400%; the fits already fill the screen, so doubling them is plenty. */
export function scaleMax(fit: ReaderFit): number {
  return fit === 'original' ? 400 : 200
}

/** The two page backgrounds. OLED is true black so the panel edge disappears on an OLED panel. */
export const BACKGROUNDS = {
  dark: '#0a0a0b',
  oled: '#000000',
} as const

/**
 * The fallback under everything, used only for the moment before the manifest arrives and as the
 * base for a merge. What a series actually opens with is resolved on the server: its own override,
 * then a pinned reading profile, then the profile claiming its type, then these.
 */
export const DEFAULT_PREFS: ReaderPrefs = {
  mode: 'paged',
  direction: 'rtl',
  fit: 'height',
  pageGap: 0,
  preload: 3,
  tapZones: true,
  showPageNumber: true,
  splitWidePages: false,
  autoNextChapter: true,
  chapterBanner: true,
  background: BACKGROUNDS.dark,
  scale: 100,
  navigation: 'auto',
  smoothScroll: true,
  adaptiveScroll: true,
  hideCredits: false,
  dim: 0,
  filter: 'none',
  keepAwake: true,
  splitWide: 'off',
  cropBorders: false,
  autoWebtoon: true,
  enhance: 'off',
  enhanceMethod: 'a4k-m',
  enhanceFallback: 'a4k-m',
  enhanceSkipTiers: ['volume'],
  pageAlign: 'center',
  evenPages: 'stretch',
}

/** The enhance level a chapter actually gets: off when its file's tier is one the prefs skip. */
export function enhanceFor(prefs: Pick<ReaderPrefs, 'enhance' | 'enhanceSkipTiers'>, tier: QualityTierName | undefined): ReaderEnhance {
  return tier && prefs.enhanceSkipTiers.includes(tier) ? 'off' : prefs.enhance
}

/** The CSS filter for the page images, or undefined when the prefs ask for none. */
export function toneFilter(prefs: Pick<ReaderPrefs, 'dim' | 'filter'>): string | undefined {
  const parts: string[] = []
  if (prefs.dim > 0) parts.push(`brightness(${(100 - prefs.dim) / 100})`)
  if (prefs.filter === 'grayscale') parts.push('grayscale(1)')
  else if (prefs.filter === 'sepia') parts.push('sepia(1)')
  else if (prefs.filter === 'invert') parts.push('invert(1) hue-rotate(180deg)')
  return parts.length > 0 ? parts.join(' ') : undefined
}

/**
 * What the reader's picker is set to. `'auto'` means nothing series-specific: the series' type
 * chooses a profile, or the global defaults apply. A number is a profile pinned to this series by
 * hand, and `'series'` is an ad-hoc override belonging to this series alone.
 */
export type PrefsSelection = 'auto' | 'series' | number

const SAVE_DEBOUNCE_MS = 700

/** The picker value implied by a resolution: a pin beats auto, an override beats both. */
function selectionOf(resolved: Resolution): PrefsSelection {
  if (resolved.source === 'Series') return 'series'
  return resolved.pinnedProfileId ?? 'auto'
}

interface Resolution {
  source: PrefsSource
  profileId: number | null
  pinnedProfileId: number | null
  autoProfileId: number | null
}

/**
 * Reader preferences, persisted on the server. Edits go to whatever is currently in force, which is
 * the whole point of profiles: tuning the reader while a manhwa is open retunes the Webtoon profile
 * and therefore every manhwa, instead of leaving a per-series override behind on each one.
 *
 * The three destinations, in the order the server resolves them:
 * - an ad-hoc override on this series (`PUT reader/series/{id}/prefs`)
 * - the reading profile in force, pinned or auto-selected (`PUT readingprofiles/{id}`)
 * - the user's global defaults (`PUT settings/reader`)
 */
export function useReaderPrefs(manifest: ReaderManifest | undefined) {
  const [prefs, setPrefs] = useState<ReaderPrefs>(DEFAULT_PREFS)
  const [resolved, setResolved] = useState<Resolution>({
    source: 'Global',
    profileId: null,
    pinnedProfileId: null,
    autoProfileId: null,
  })
  const seriesId = manifest?.seriesId
  const { data: profiles } = useReadingProfiles()

  // Adopt the server's copy once per series; re-adopting on every manifest (i.e. every chapter
  // turn) would throw away an unsaved in-session change.
  const adoptedFor = useRef<number | null>(null)

  useEffect(() => {
    if (!manifest || adoptedFor.current === manifest.seriesId) return
    adoptedFor.current = manifest.seriesId
    setPrefs({ ...DEFAULT_PREFS, ...manifest.prefs })
    setResolved({
      source: manifest.prefsSource,
      profileId: manifest.profileId,
      pinnedProfileId: manifest.pinnedProfileId,
      autoProfileId: manifest.autoProfileId,
    })
  }, [manifest])

  // Carried through so a prefs write doesn't clobber the push-back setting, which lives on the same
  // endpoint but is never edited from the reader.
  const pushToKavita = useRef(false)
  useEffect(() => {
    void api<{ pushToKavita: boolean }>('/settings/reader')
      .then((s) => {
        pushToKavita.current = s.pushToKavita
      })
      .catch(() => {})
  }, [])

  // Read through a ref so the debounced save always writes to the destination in force at the time
  // it fires, not the one captured when the first keystroke of a burst landed.
  const target = useRef<{ resolved: Resolution; profiles: ReadingProfile[] }>({
    resolved,
    profiles: [],
  })
  target.current = { resolved, profiles: profiles ?? [] }

  const save = useCallback(
    (next: ReaderPrefs) => {
      const { resolved: current, profiles: known } = target.current

      if (current.source === 'Series' && seriesId) {
        void api(`/reader/series/${seriesId}/prefs`, {
          method: 'PUT',
          body: JSON.stringify({ prefs: next }),
        }).catch(() => {})
        return
      }

      // A profile write is a full replace, so its name and type claims have to be resent. If the
      // list hasn't loaded the edit would blank both, so fall through to the global defaults
      // rather than corrupting a profile.
      const profile = known.find((p) => p.id === current.profileId)
      if (current.source === 'Profile' && profile) {
        void api(`/readingprofiles/${profile.id}`, {
          method: 'PUT',
          body: JSON.stringify({ name: profile.name, prefs: next, seriesTypes: profile.seriesTypes }),
        }).catch(() => {})
        return
      }

      void api('/settings/reader', {
        method: 'PUT',
        body: JSON.stringify({ defaults: next, pushToKavita: pushToKavita.current }),
      }).catch(() => {})
    },
    [seriesId],
  )

  const timer = useRef<ReturnType<typeof setTimeout> | null>(null)
  const update = useCallback(
    (patch: Partial<ReaderPrefs>) => {
      setPrefs((current) => {
        const next = { ...current, ...patch }
        if (timer.current) clearTimeout(timer.current)
        timer.current = setTimeout(() => save(next), SAVE_DEBOUNCE_MS)
        return next
      })
    },
    [save],
  )

  /**
   * Repoints the series at a different source of settings. The server re-resolves and hands back
   * the answer, so the reader shows what it will actually open with next time rather than the
   * client guessing.
   */
  const setSelection = useCallback(
    (next: PrefsSelection) => {
      if (!seriesId) return

      // Any queued knob edit belongs to the destination being left behind. Flushing it would write
      // it somewhere new; dropping it is what the user asked for by switching.
      if (timer.current) clearTimeout(timer.current)

      const request =
        next === 'series'
          ? api<ResolvedReaderPrefs>(`/reader/series/${seriesId}/prefs`, {
              method: 'PUT',
              // Carry the current look across, so switching to a per-series override starts from
              // what is on screen instead of snapping to defaults.
              body: JSON.stringify({ prefs }),
            })
          : api<ResolvedReaderPrefs>(`/reader/series/${seriesId}/profile`, {
              method: 'PUT',
              body: JSON.stringify({ profileId: next === 'auto' ? null : next }),
            })

      void request
        .then((answer) => {
          setPrefs({ ...DEFAULT_PREFS, ...answer.prefs })
          setResolved(answer)
        })
        .catch(() => {})
    },
    [prefs, seriesId],
  )

  return {
    prefs,
    update,
    selection: selectionOf(resolved),
    setSelection,
    /** Which of the three destinations an edit lands in, for the "applies to" hint. */
    source: resolved.source,
    /** The profile the series' type picks, so "Auto" can say which one that is. */
    autoProfileId: resolved.autoProfileId,
    profiles: profiles ?? [],
  }
}
