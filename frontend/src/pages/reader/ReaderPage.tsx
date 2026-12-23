import { Button, Center, Stack, Text } from '@mantine/core'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { api } from '../../api/client'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Link, useLocation, useNavigate, useParams } from 'react-router-dom'
import { notifications } from '@mantine/notifications'
import { IconTrophy } from '@tabler/icons-react'
import { Trans } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import {
  flushProgress,
  useBookmarks,
  useReaderManifest,
  useToggleBookmark,
} from '../../api/reader'
import type { UnlockedAchievement } from '../../api/reader'
import { useMarkAchievementsSeen } from '../../api/hooks'
import ChapterBanner from './ChapterBanner'
import ChapterEnd from './ChapterEnd'
import ShortcutSheet from './ShortcutSheet'
import ContinuousView from './ContinuousView'
import type { StripTracker } from './useStripGutters'
import PagedView from './PagedView'
import PageStrip from './PageStrip'
import ReaderToolbar from './ReaderToolbar'
import { probeWebtoon } from './pageShape'
import { enhanceFor, navigatesVertically, scaleMax, toneFilter, useReaderPrefs, type ReaderPrefs } from './prefs'
import { serverModelFor, useServerEnhance } from './useServerEnhance'
import ServerEnhanceStatus from './ServerEnhanceStatus'
import { useWakeLock } from './useWakeLock'
import { usePinchZoom } from './usePinchZoom'
import { usePageUrls, usePreload, useWarmChapter } from './usePageUrls'
import { useReaderProgress } from './useReaderProgress'
import { useReadingClock } from './useReadingClock'
import { spineVars } from '../../lib/spine'
import { useStitched } from './stitchPages'
import { spreadIndexOf, stripGroups, usePageAspects, useSpreads } from './useSpreads'
import { useBookEnd } from './backCover'
import { contentPage } from './bookLayout'
import { useNativeAction, useNativeLayout, useNativeTurn } from '../../lib/nativeApp'
import { useTapZones } from '../../api/tapZones'
import TapZoneHint from '../../components/reader/TapZoneHint'
import { actionAt, layoutFor } from '../../lib/tapZones'

// Pages from the end of a chapter at which the next chapter starts warming up.
const WARM_NEXT_WITHIN = 3
const ZOOM_STEP = 0.25
const ZOOM_MAX = 4
const CHROME_HIDE_MS = 4000
const CHAPTER_ADVANCE_COOLDOWN_MS = 800

/**
 * Whether the chapter at `urls` reads as a webtoon, once known; undefined while the probe runs.
 * False whenever detection does not apply, so nothing waits on it.
 */
function useWebtoonGuess(urls: string[], active: boolean, from: number): boolean | undefined {
  const [guess, setGuess] = useState<{ urls: string[]; webtoon: boolean } | null>(null)
  useEffect(() => {
    if (!active || urls.length === 0) return
    const controller = new AbortController()
    void probeWebtoon(urls, from, controller.signal).then((webtoon) => {
      if (!controller.signal.aborted) setGuess({ urls, webtoon })
    })
    return () => controller.abort()
  }, [urls, active, from])
  if (!active) return false
  return guess?.urls === urls ? guess.webtoon : undefined
}

/**
 * The chromeless reader. Rendered outside the AppShell (see App.tsx) so it owns the whole
 * viewport, and always dark regardless of the theme preset, the same choice the Rewind overlay
 * makes, because page art has to sit on neutral black.
 */
export default function ReaderPage() {
  const { chapterId: param } = useParams()
  const chapterId = Number(param)
  const navigate = useNavigate()
  const cameFromLite = (useLocation().state as { lite?: boolean } | null)?.lite === true
  const queryClient = useQueryClient()
  const { data: manifest, isLoading, isError, isFetching } = useReaderManifest(chapterId)
  const {
    prefs: savedPrefs,
    update,
    selection,
    setSelection,
    source,
    autoProfileId,
    profiles,
  } = useReaderPrefs(manifest)
  // Auto follows the current window without changing the saved preference; Android also
  // applies the app's dual-page toggle through its layout bridge.
  const { dual: wideWindow } = useNativeLayout()
  const basePrefs = useMemo(
    () => (savedPrefs.mode === 'auto' ? { ...savedPrefs, mode: wideWindow ? ('double' as const) : ('paged' as const) } : savedPrefs),
    [wideWindow, savedPrefs],
  )

  const pageCount = manifest?.pageCount ?? 0
  const urls = usePageUrls(chapterId, pageCount, manifest?.pageVersion)
  // A layout or fit picked by hand during this visit to the series. Webtoon detection only stands
  // in for a choice nobody made, so either one ends it for the series.
  const [handPicked, setHandPicked] = useState<{ seriesId: number; mode: boolean; fit: boolean } | null>(null)
  const picked = handPicked != null && handPicked.seriesId === manifest?.seriesId ? handPicked : null
  const autoWanted = basePrefs.autoWebtoon && basePrefs.mode !== 'vertical' && !picked?.mode && pageCount > 0
  const webtoon = useWebtoonGuess(urls, autoWanted, manifest?.resumePage ?? 0)
  const autoVertical = autoWanted && webtoon === true
  // Fit height squeezes every slice of a strip to one screen; 1:1 is what the Webtoon profile uses.
  const prefs = useMemo(
    () =>
      autoVertical
        ? {
            ...basePrefs,
            mode: 'vertical' as const,
            fit: !picked?.fit && basePrefs.fit === 'height' ? ('original' as const) : basePrefs.fit,
          }
        : basePrefs,
    [basePrefs, autoVertical, picked?.fit],
  )
  const edit = useCallback(
    (patch: Partial<ReaderPrefs>) => {
      const seriesId = manifest?.seriesId
      if (seriesId != null && ('mode' in patch || 'fit' in patch)) {
        setHandPicked((current) => {
          const same = current?.seriesId === seriesId ? current : null
          return { seriesId, mode: Boolean(same?.mode) || 'mode' in patch, fit: Boolean(same?.fit) || 'fit' in patch }
        })
      }
      update(patch)
    },
    [manifest, update],
  )

  const [page, setPage] = useState(0)
  // Bumped on every *explicit* jump (resume, toolbar scrub, page-strip click, Home/End) so
  // ContinuousView knows to scroll. Plain page updates from its own scroll tracking don't touch
  // this: scrolling to match a page the user just scrolled to would fight the scroll itself.
  const [seekVersion, setSeekVersion] = useState(0)
  // Which half of a split wide page is up, in reading order. Progress only ever sees `page`.
  const [half, setHalf] = useState<0 | 1>(0)
  const seekToPage = useCallback((index: number, toHalf: 0 | 1 = 0) => {
    setPage(index)
    setHalf(toHalf)
    setSeekVersion((v) => v + 1)
  }, [])
  /** The chapter whose saved position has been applied; gates every progress write. */
  const [resumedFor, setResumedFor] = useState<number | null>(null)
  // Set just before navigating to a *previous* chapter: stepping backward off page 1 should land
  // on that chapter's last page, not wherever it was last resumed (page 1 for a completed one).
  const enterAtEndRef = useRef(false)
  const lastTransitionRef = useRef(0)
  const leavingRef = useRef(false)
  // The chrome starts hidden and is summoned by a tap in the middle of the page: the art gets
  // the whole viewport until you ask for controls.
  const [chrome, setChrome] = useState(false)
  const [chromeHeld, setChromeHeld] = useState(false)
  const [fullscreen, setFullscreen] = useState(false)
  const [stripOpen, setStripOpen] = useState(false)
  const [zoom, setZoom] = useState(1)
  const [incognito, setIncognito] = useState(false)
  const [atEnd, setAtEnd] = useState(false)
  // The chapter this visit ran off the end of. Sticky, so "Stay here" and paging back cannot take
  // the completion back out of a write that has not gone out yet.
  const [finishedFor, setFinishedFor] = useState<number | null>(null)
  const [shortcutsOpen, setShortcutsOpen] = useState(false)
  const surfaceRef = useRef<HTMLDivElement>(null)
  // Set when vertical navigation steps back off the top of a page: the page before it opens at its
  // bottom, where reading left off, rather than at the top. Cleared once the image has loaded and
  // the scroll has actually been placed.
  const landAtBottomRef = useRef(false)
  const vertical = navigatesVertically(prefs)

  const thumbs = usePageUrls(chapterId, stripOpen ? pageCount : 0, manifest?.pageVersion, true)
  const { wide, strip, measure: measureAspect, sheetAspect } = usePageAspects(urls, prefs.mode !== 'vertical')
  // Inside-cover blanks and the back cover use separate resources, without moving archive indexes.
  const bookEnd = useBookEnd(prefs.mode !== 'vertical', manifest?.seriesId, manifest?.seriesCoverUrl, pageCount, sheetAspect, urls)
  const bookUrls = useMemo(
    () => (bookEnd.length > 0 && urls.length === pageCount ? [...urls, ...bookEnd] : urls),
    [urls, bookEnd, pageCount],
  )
  const measure = useCallback(
    (index: number, image: HTMLImageElement) => {
      if (index < pageCount) measureAspect(index, image)
    },
    [measureAspect, pageCount],
  )
  const groups = useMemo(() => (prefs.mode === 'vertical' ? [] : stripGroups(strip, pageCount)), [strip, pageCount, prefs.mode])
  const allSpreads = useSpreads(bookUrls.length, wide, prefs.mode === 'double', prefs.mode === 'vertical' ? undefined : pageCount, groups)
  const pagedUrls = useStitched(bookUrls, groups)
  // The strips live inside their page's stitched image, so the book draws only the page.
  const stripped = useMemo(() => new Set(groups.flatMap((group) => group.slice(1))), [groups])
  const drawn = useCallback((spread: number[]) => spread.filter((index) => !stripped.has(index)), [stripped])
  // Credit and notice pages left out are display only: page indexes stay the chapter's own.
  const { data: credits } = useQuery({
    queryKey: ['reader-credits', chapterId, manifest?.pageVersion],
    queryFn: () => api<{ headPages: number; tailPages: number }>(`/reader/chapter/${chapterId}/credits`),
    enabled: prefs.hideCredits && pageCount >= 6 && manifest?.chapterId === chapterId,
    staleTime: Infinity,
  })
  const head = prefs.hideCredits ? (credits?.headPages ?? 0) : 0
  const tail = prefs.hideCredits ? (credits?.tailPages ?? 0) : 0
  const hidden = useMemo(
    () => new Set(Array.from({ length: pageCount }, (_, i) => i).filter((i) => i < head || i >= pageCount - tail)),
    [pageCount, head, tail],
  )
  const spreads = useMemo(
    () => (hidden.size === 0 ? allSpreads : allSpreads.map((s) => s.filter((i) => !hidden.has(i))).filter((s) => s.length > 0)),
    [allSpreads, hidden],
  )
  useEffect(() => {
    if (hidden.has(page)) seekToPage(page < head ? head : pageCount - 1 - tail)
  }, [hidden, page, head, tail, pageCount, seekToPage])
  const drawnSpreads = useMemo(() => spreads.map(drawn), [spreads, drawn])
  const spreadIndex = useMemo(() => spreadIndexOf(spreads, page), [spreads, page])
  const drawnSpread = useMemo(() => drawn(spreads[spreadIndex] ?? [0]), [drawn, spreads, spreadIndex])
  // `page` is a spread's first index; the position on record is the furthest page on screen.
  const shownTo = useMemo(() => Math.max(...(spreads[spreadIndex] ?? [page]).map((index) => contentPage(index, pageCount))), [spreads, spreadIndex, page, pageCount])
  const splitting = prefs.mode === 'paged' && prefs.splitWide === 'split'
  // A half only means something while splitting, so a page reached any other way starts on the first.
  useEffect(() => {
    if (!splitting) setHalf(0)
  }, [splitting])
  // The first half of a wide last page is not the end of the chapter: it completes once the second
  // half is up, so until then the position on record stops a page short.
  const heldBack = splitting && half === 0 && wide[shownTo] && shownTo >= pageCount - 1
  const lastPage = Math.max(0, pageCount - 1)
  // The last page shown completes the chapter, as the real last page does.
  const reached = tail > 0 && shownTo >= pageCount - 1 - tail ? lastPage : shownTo
  const recordedTo = Math.min(lastPage, heldBack ? Math.max(0, shownTo - 1) : reached)
  // On the blank pages or the back cover, everything that names a page names the last real one.
  const shownPage = contentPage(page, pageCount)
  const shownLast = Math.min(shownTo, lastPage)

  // A page turn in the paged layouts starts at the top of the new page. The surface kept the old
  // page's scroll position, so a tall page turned from its bottom opened the next one part-way down.
  useEffect(() => {
    const el = surfaceRef.current
    if (!el || prefs.mode === 'vertical') return
    el.scrollTop = landAtBottomRef.current ? el.scrollHeight : 0
  }, [spreadIndex, chapterId, prefs.mode])

  const { data: bookmarks } = useBookmarks(chapterId)
  const toggleBookmark = useToggleBookmark(chapterId)
  const bookmarkedPages = useMemo(
    () => new Set((bookmarks ?? []).map((b) => b.pageIndex)),
    [bookmarks],
  )
  const bookmarked = bookmarkedPages.has(shownPage)

  usePreload(bookUrls, page, prefs.mode === 'vertical' ? 0 : prefs.preload, measure)

  const tone = toneFilter(prefs)
  useWakeLock(prefs.keepAwake)
  // The preload window counts spreads, so double-page mode warms as many turns as single-page does.
  const preloadPages = useMemo(
    () =>
      prefs.mode === 'vertical' || prefs.preload <= 0
        ? []
        : spreads.slice(spreadIndex, spreadIndex + 1 + prefs.preload).flat(),
    [spreads, spreadIndex, prefs.mode, prefs.preload],
  )
  const enhance = enhanceFor(prefs, manifest?.tier)
  const serverModel = manifest
    ? serverModelFor(enhance, prefs.enhanceMethod, manifest.enhanceServer, !navigator.onLine)
    : null
  // The strip sizes its own range from the pages' pixels, so the server follows it there.
  const [stripRange, setStripRange] = useState<{ pages: number[]; beyond: number }>({ pages: [], beyond: 0 })
  const onEnhanceRange = useCallback((pages: number[], beyond: number) => setStripRange({ pages, beyond }), [])
  const enhanceWindow = useMemo(() => {
    if (!serverModel) return []
    if (prefs.mode !== 'vertical') {
      const window = preloadPages.length > 0 ? preloadPages : (spreads[spreadIndex] ?? [])
      return window.filter((index) => index < pageCount)
    }
    return stripRange.pages
  }, [serverModel, prefs.mode, preloadPages, spreads, spreadIndex, stripRange, pageCount])
  // A window that runs past the last page carries on into the next chapter's first pages.
  const nextChapterId = manifest?.nextChapterId ?? null
  const beyondEnd =
    !serverModel || nextChapterId == null || resumedFor !== chapterId
      ? 0
      : prefs.mode === 'vertical'
        ? stripRange.beyond
        : prefs.preload > 0
          ? Math.max(0, spreadIndex + 1 + prefs.preload - spreads.length) * (prefs.mode === 'double' ? 2 : 1)
          : 0
  const enhanceNext = useMemo(
    () =>
      nextChapterId != null && beyondEnd > 0
        ? { chapterId: nextChapterId, pages: Array.from({ length: beyondEnd }, (_, index) => index) }
        : null,
    [nextChapterId, beyondEnd],
  )
  // On `auto` the server is asked only for pages a view has measured as stretched.
  const [stretchedPages, setStretchedPages] = useState<ReadonlySet<number>>(() => new Set())
  const server = useServerEnhance(
    chapterId,
    serverModel,
    enhanceWindow,
    manifest?.pageVersion,
    enhance === 'auto' ? stretchedPages : null,
    enhanceNext,
  )
  const serverStates = server?.states
  const enhancedPages = useMemo(
    () =>
      serverStates
        ? new Set([...serverStates].filter(([, state]) => state === 'ready').map(([index]) => index))
        : undefined,
    [serverStates],
  )
  // How many pages from the end of a chapter the next chapter's first pages start loading. Held back until
  // this chapter's own resume has landed, so the warm-up never competes with the pages being opened.
  const nearEnd =
    atEnd ||
    (pageCount > 0 &&
      (prefs.mode === 'vertical'
        ? page >= pageCount - WARM_NEXT_WITHIN
        : spreadIndex >= spreads.length - WARM_NEXT_WITHIN))
  useWarmChapter(
    manifest?.nextChapterId ?? null,
    resumedFor === manifest?.chapterId && nearEnd && prefs.preload > 0,
    Math.max(2, prefs.preload),
  )

  /**
   * Achievements ride back on the write that completes a chapter, so the toast needs no second
   * request and no hub subscription. Acknowledging them is what stops the same unlock announcing
   * itself on every page turn after the one that earned it.
   */
  const { mutate: markSeenMutate } = useMarkAchievementsSeen()
  const onAchievementsUnlocked = useCallback(
    (unlocked: UnlockedAchievement[]) => {
      for (const achievement of unlocked) {
        notifications.show({
          title: achievement.tierName
            ? `${achievement.name} · ${achievement.tierName}`
            : achievement.name,
          message: now`Achievement unlocked`,
          icon: <IconTrophy size={18} />,
          autoClose: 6000,
        })
      }

      markSeenMutate(unlocked.map((a) => a.id))
    },
    [markSeenMutate],
  )

  // The position writer stays off until the chapter has resumed. `page` is 0 until then, and
  // writing that would overwrite the saved position with page 1, the very thing being resumed to.
  const tracking = resumedFor === manifest?.chapterId && !incognito
  const finished = finishedFor != null && finishedFor === manifest?.chapterId
  // Lives here rather than inside the progress hook so a chapter change can hand its banked
  // seconds to the same flush that writes the position out.
  const clock = useReadingClock(tracking)
  const { settle: settleProgress } = useReaderProgress(
    manifest?.chapterId,
    finished ? pageCount - 1 : recordedTo,
    finished,
    tracking,
    clock,
    onAchievementsUnlocked,
  )

  /**
   * Resume where the chapter was left off, once per chapter, and only off a freshly fetched
   * manifest. React Query serves the cached one first on a reopen, and its `resumePage` is a
   * snapshot from the previous visit: applying it would jump to page 1 and then save that.
   */
  useEffect(() => {
    if (!manifest || isFetching || resumedFor === manifest.chapterId) return
    setResumedFor(manifest.chapterId)
    const toEnd = enterAtEndRef.current
    enterAtEndRef.current = false
    seekToPage(toEnd ? Math.max(0, manifest.pageCount - 1) : manifest.resumePage)
    setZoom(1)
    setAtEnd(false)
    setFinishedFor(null)
    leavingRef.current = false
    lastTransitionRef.current = Date.now()
  }, [manifest, isFetching, resumedFor, seekToPage])

  // Own the viewport: no page scrolling behind the reader, and always-dark chrome.
  useEffect(() => {
    document.body.classList.add('reader-open')
    return () => document.body.classList.remove('reader-open')
  }, [])

  // Auto-hide, unless the toolbar is holding it open (cursor over a bar, or a menu is up):
  // yanking the controls out from under an open settings popover would close it mid-click.
  useEffect(() => {
    if (!chrome || chromeHeld) return
    const timer = setTimeout(() => setChrome(false), CHROME_HIDE_MS)
    return () => clearTimeout(timer)
  }, [chrome, chromeHeld, page])

  useEffect(() => {
    const onChange = () => setFullscreen(Boolean(document.fullscreenElement))
    document.addEventListener('fullscreenchange', onChange)
    return () => document.removeEventListener('fullscreenchange', onChange)
  }, [])

  const toggleFullscreen = useCallback(() => {
    if (document.fullscreenElement) {
      void document.exitFullscreen().catch(() => {})
    } else {
      void document.documentElement.requestFullscreen().catch(() => {})
    }
  }, [])

  /**
   * Moves to another chapter, flushing the current position first. `complete` is passed
   * explicitly on a forward exit so leaving the last page counts as read even when the
   * debounced write hasn't fired yet.
   */
  const goToChapter = useCallback(
    async (target: number | null, complete: boolean, toEnd = false) => {
      if (target === null || leavingRef.current) return
      leavingRef.current = true
      enterAtEndRef.current = toEnd
      // Same gate as the position writer: before the resume lands, `page` is 0 and not a position.
      if (manifest && tracking) {
        const done = complete || finished
        await settleProgress()
        const unlocked = await flushProgress(
          manifest.chapterId,
          done ? pageCount - 1 : recordedTo,
          done || undefined,
          // Banked time belongs to the chapter being left, and the next chapter's clock starts
          // from nothing, so it has to go out with this write or it is lost.
          clock.take(),
        ).catch(() => [] as UnlockedAchievement[])
        if (unlocked.length > 0) onAchievementsUnlocked(unlocked)
        void queryClient.invalidateQueries({ queryKey: ['reader-progress', manifest.seriesId] })
        void queryClient.invalidateQueries({ queryKey: ['reader-continue', manifest.seriesId] })
        void queryClient.invalidateQueries({ queryKey: ['series'] })
      }
      // ReaderPage stays mounted across /read/:chapterId changes, so a manifest cached from an
      // earlier visit to `target` would otherwise be served as-is (staleTime is Infinity) with its
      // now-stale resumePage. Drop it so the coming mount always fetches fresh.
      queryClient.removeQueries({ queryKey: ['reader-manifest', target] })
      navigate(`/read/${target}`, { replace: true, state: cameFromLite ? { lite: true } : undefined })
    },
    [
      manifest,
      navigate,
      cameFromLite,
      recordedTo,
      pageCount,
      queryClient,
      tracking,
      clock,
      finished,
      settleProgress,
      onAchievementsUnlocked,
    ],
  )

  const reachEnd = useCallback(() => {
    lastTransitionRef.current = Date.now()
    setAtEnd(true)
    if (manifest && tracking) setFinishedFor(manifest.chapterId)
  }, [manifest, tracking])

  // A double tap or a fling must not carry through a chapter boundary and straight out the other side.
  const settling = useCallback(
    () => Date.now() - lastTransitionRef.current < CHAPTER_ADVANCE_COOLDOWN_MS,
    [],
  )

  const next = useCallback(() => {
    // On the end screen the forward key is the "second press" it asks for.
    if (atEnd) {
      if (settling()) return
      if (manifest?.nextChapterId != null) void goToChapter(manifest.nextChapterId, true)
      return
    }
    if (splitting && half === 0 && wide[page]) {
      setHalf(1)
      return
    }
    const nextSpread = spreads[spreadIndex + 1]
    if (nextSpread) {
      seekToPage(nextSpread[0])
      return
    }
    if (manifest?.nextChapterId == null) {
      reachEnd()
      return
    }
    // Auto-advance means what it says: the page turn off the last page lands in the next chapter.
    // With it off, an interstitial instead: the chapter ends where you asked it to, and the jump
    // is a deliberate second press.
    if (settling()) return
    if (prefs.autoNextChapter) void goToChapter(manifest.nextChapterId, true)
    else reachEnd()
  }, [atEnd, spreads, spreadIndex, manifest, prefs.autoNextChapter, goToChapter, seekToPage, reachEnd, settling, splitting, half, wide, page])

  /** Continuous mode's equivalent of `next()` hitting the chapter boundary: no spreads to check,
   *  the strip only ever has one more chapter to reach for. */
  const continuousPastEnd = useCallback(() => {
    if (settling()) return
    if (manifest?.nextChapterId == null) {
      reachEnd()
      return
    }
    if (prefs.autoNextChapter) void goToChapter(manifest.nextChapterId, true)
    else reachEnd()
  }, [manifest, prefs.autoNextChapter, goToChapter, reachEnd, settling])

  const previous = useCallback(() => {
    if (atEnd) {
      setAtEnd(false)
      return
    }
    if (splitting && half === 1) {
      setHalf(0)
      return
    }
    const previousSpread = spreads[spreadIndex - 1]
    if (previousSpread) {
      // Stepping back onto a split page lands on the half read last.
      seekToPage(previousSpread[0], splitting && wide[previousSpread[0]] ? 1 : 0)
    } else if (manifest?.previousChapterId != null) {
      void goToChapter(manifest.previousChapterId, false, true)
    }
  }, [spreads, spreadIndex, manifest, goToChapter, atEnd, seekToPage, splitting, half, wide])

  const onPageMeasured = useCallback(
    (index: number, image: HTMLImageElement) => {
      measure(index, image)
      const el = surfaceRef.current
      if (landAtBottomRef.current && el) {
        el.scrollTop = el.scrollHeight
        landAtBottomRef.current = false
      }
    },
    [measure],
  )

  const stripTracker = useRef<StripTracker>({ framedTarget: null })
  const turns = useRef<{ from: number; top: number; direction: 1 | -1 }[]>([])

  /** Scrolls the surface most of a screen; false when already at that edge, so the caller turns the page. */
  const scrollStep = useCallback(
    (direction: 1 | -1): boolean => {
      const el = surfaceRef.current
      if (!el) return false
      const room = direction > 0 ? el.scrollHeight - el.clientHeight - el.scrollTop : el.scrollTop
      if (room <= 2) return false
      const reduceMotion = window.matchMedia('(prefers-reduced-motion: reduce)').matches
      const from = el.scrollTop
      // 85% leaves a strip of the previous screen in view, so the eye keeps its place.
      let top = from + direction * Math.min(room, el.clientHeight * 0.85)
      if (prefs.adaptiveScroll && prefs.mode === 'vertical') {
        // Turning back right after an adaptive turn returns to where it started.
        const last = turns.current.at(-1)
        if (last && last.direction !== direction && Math.abs(last.top - from) <= 2) {
          top = last.from
          turns.current.pop()
        } else {
          top = stripTracker.current.framedTarget?.(from, direction, el.scrollHeight - el.clientHeight) ?? top
          turns.current = [...turns.current.slice(-63), { from, top, direction }]
        }
      }
      el.scrollTo({ top, behavior: prefs.smoothScroll && !reduceMotion ? 'smooth' : 'auto' })
      return true
    },
    [prefs.smoothScroll, prefs.adaptiveScroll, prefs.mode],
  )

  /** "Next" under vertical navigation: down through the page first, then on to the next one. */
  const forward = useCallback(() => {
    if (vertical && !atEnd && scrollStep(1)) return
    next()
  }, [vertical, atEnd, scrollStep, next])

  const backward = useCallback(() => {
    if (vertical && !atEnd && scrollStep(-1)) return
    if (vertical && prefs.mode !== 'vertical') landAtBottomRef.current = true
    previous()
  }, [vertical, atEnd, scrollStep, previous, prefs.mode])

  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (event.defaultPrevented || event.metaKey || event.ctrlKey || event.altKey) return
      const target = event.target as HTMLElement | null
      if (target && ['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName)) return

      // The sheet is read, not driven: while it is up the only keys that do anything close it.
      if (shortcutsOpen) {
        if (event.key === 'Escape' || event.key === '?') {
          event.preventDefault()
          setShortcutsOpen(false)
        }
        return
      }

      // In right-to-left reading the left arrow advances; in left-to-right it goes back.
      const forwardKey = prefs.direction === 'rtl' ? 'ArrowLeft' : 'ArrowRight'
      const backKey = prefs.direction === 'rtl' ? 'ArrowRight' : 'ArrowLeft'

      switch (event.key) {
        case forwardKey:
          event.preventDefault()
          next()
          break
        case backKey:
          event.preventDefault()
          previous()
          break
        case 'ArrowDown':
        case 'PageDown':
          if (vertical) {
            event.preventDefault()
            forward()
          }
          break
        case 'ArrowUp':
        case 'PageUp':
          if (vertical) {
            event.preventDefault()
            backward()
          }
          break
        case ' ':
          if (vertical) {
            event.preventDefault()
            if (event.shiftKey) backward()
            else forward()
          } else if (prefs.mode !== 'vertical' || atEnd) {
            // Continuous mode with horizontal navigation keeps the browser's own space-to-scroll,
            // except on the end screen, where there is nothing to scroll.
            event.preventDefault()
            if (event.shiftKey) previous()
            else next()
          }
          break
        case 'Home':
          event.preventDefault()
          seekToPage(0)
          break
        case 'End':
          event.preventDefault()
          seekToPage(Math.max(0, pageCount - 1))
          break
        case 'f':
          toggleFullscreen()
          break
        case 'd':
          update({ direction: prefs.direction === 'rtl' ? 'ltr' : 'rtl' })
          break
        case 'b':
          toggleBookmark.mutate(shownPage)
          break
        case 't':
          setStripOpen((open) => !open)
          break
        case 'c':
          update({ cropBorders: !prefs.cropBorders })
          break
        case '1':
          update({ mode: 'paged' })
          break
        case '2':
          update({ mode: 'double' })
          break
        case '3':
          update({ mode: 'vertical' })
          break
        // Paged views magnify for the moment; a continuous strip has no such lens, so there the
        // keys move the saved zoom instead, the same one the settings slider sets.
        case '+':
        case '=':
          if (prefs.mode === 'vertical') update({ scale: Math.min(scaleMax(prefs.fit), prefs.scale + 10) })
          else setZoom((z) => Math.min(ZOOM_MAX, z + ZOOM_STEP))
          break
        case '-':
          if (prefs.mode === 'vertical') update({ scale: Math.max(25, prefs.scale - 10) })
          else setZoom((z) => Math.max(1, z - ZOOM_STEP))
          break
        case '0':
          if (prefs.mode === 'vertical') update({ scale: 100 })
          else setZoom(1)
          break
        case '?':
          setShortcutsOpen(true)
          break
        case 'Escape':
          if (!document.fullscreenElement && manifest) navigate(cameFromLite ? '/lite' : `/series/${manifest.seriesId}`)
          break
      }
    }

    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [
    shortcutsOpen,
    atEnd,
    next,
    previous,
    forward,
    backward,
    vertical,
    pageCount,
    prefs,
    update,
    toggleFullscreen,
    manifest,
    navigate,
    cameFromLite,
    shownPage,
    toggleBookmark,
    seekToPage,
  ])

  // Volume keys, clickers and stylus buttons from the Android app. Same moves as the on-screen keys,
  // minus the reading direction: the app has already decided which way each button goes.
  useNativeTurn((direction) => {
    if (shortcutsOpen) return
    if (direction === 'next') forward()
    else backward()
  })

  useNativeAction((action) => {
    if (shortcutsOpen) return
    switch (action) {
      case 'nextChapter':
        if (manifest?.nextChapterId != null) void goToChapter(manifest.nextChapterId, true)
        break
      case 'prevChapter':
        if (manifest?.previousChapterId != null) void goToChapter(manifest.previousChapterId, false)
        break
      case 'menu':
        setChrome((visible) => !visible)
        break
      case 'bookmark':
        toggleBookmark.mutate(shownPage)
        break
      case 'zoomIn':
        if (prefs.mode === 'vertical') update({ scale: Math.min(scaleMax(prefs.fit), prefs.scale + 10) })
        else setZoom((z) => Math.min(ZOOM_MAX, z + ZOOM_STEP))
        break
      case 'zoomOut':
        if (prefs.mode === 'vertical') update({ scale: Math.max(25, prefs.scale - 10) })
        else setZoom((z) => Math.max(1, z - ZOOM_STEP))
        break
      case 'zoomReset':
        if (prefs.mode === 'vertical') update({ scale: 100 })
        else setZoom(1)
        break
      case 'close':
        if (manifest) navigate(cameFromLite ? '/lite' : `/series/${manifest.seriesId}`)
        break
    }
  })

  const { data: tapDocument } = useTapZones()
  const tapLayout = useMemo(
    () => layoutFor(tapDocument, vertical ? 'vertical' : 'horizontal', prefs.direction),
    [tapDocument, vertical, prefs.direction],
  )

  // Pinch zooms what the keyboard zooms: the saved scale in the continuous strip, the transient
  // zoom in the paged layouts. The ref carries the live value so a gesture starts from it.
  const continuous = prefs.mode === 'vertical'
  const pinchValue = useRef(1)
  pinchValue.current = continuous ? prefs.scale : zoom
  const justPinched = usePinchZoom(
    surfaceRef,
    () => pinchValue.current,
    (value) => (continuous ? update({ scale: Math.round(value) }) : setZoom(value)),
    continuous ? 25 : 1,
    continuous ? scaleMax(prefs.fit) : ZOOM_MAX,
    !atEnd,
  )

  /** Tap zones: the layout this person set up, which by default is the outer thirds paging and the middle toggling the chrome. */
  const onSurfaceClick = (event: React.MouseEvent<HTMLDivElement>) => {
    if (justPinched.current) return
    if (!prefs.tapZones || zoom !== 1 || (prefs.mode === 'vertical' && !vertical)) {
      setChrome((visible) => !visible)
      return
    }

    const bounds = event.currentTarget.getBoundingClientRect()
    const action = actionAt(
      tapLayout,
      (event.clientX - bounds.left) / bounds.width,
      (event.clientY - bounds.top) / bounds.height,
    )
    switch (action) {
      case 'next':
        if (vertical) forward()
        else next()
        break
      case 'prev':
        if (vertical) backward()
        else previous()
        break
      case 'menu':
        setChrome((visible) => !visible)
        break
      case 'nextChapter':
        if (manifest?.nextChapterId != null) void goToChapter(manifest.nextChapterId, true)
        break
      case 'prevChapter':
        if (manifest?.previousChapterId != null) void goToChapter(manifest.previousChapterId, false)
        break
      case 'bookmark':
        toggleBookmark.mutate(shownPage)
        break
      case 'none':
        break
    }
  }

  if (isLoading) {
    return (
      <div className="reader-root">
        <Center h="100dvh">
          <div className="reader-page-skeleton" aria-hidden />
        </Center>
      </div>
    )
  }

  if (isError || !manifest) {
    return (
      <div className="reader-root">
        <Center h="100dvh">
          <Stack align="center" gap="sm">
            <Text c="var(--ink-3)">
              <Trans>This chapter has no readable file.</Trans>
            </Text>
            <Button component={Link} to="/library" variant="light">
              <Trans>Back to library</Trans>
            </Button>
          </Stack>
        </Center>
      </div>
    )
  }

  // The manifest's read count is a snapshot from when the chapter opened, so finishing this one on
  // screen is added here, on the same condition the server uses. Incognito writes nothing.
  const readingCounted =
    !incognito && !manifest.completed && (finished || recordedTo >= manifest.pageCount - 1)

  return (
    <div className="reader-root" style={{ ...spineVars(manifest.seriesSpineColor, 'dark'), background: prefs.background }}>
      <ReaderToolbar
        manifest={manifest}
        backTo={cameFromLite ? '/lite' : undefined}
        page={shownPage}
        onSeek={seekToPage}
        onPrevChapter={() => void goToChapter(manifest.previousChapterId, false)}
        onNextChapter={() => void goToChapter(manifest.nextChapterId, true)}
        prefs={savedPrefs}
        onPrefs={edit}
        autoLayout={autoVertical}
        selection={selection}
        onSelection={setSelection}
        source={source}
        autoProfileId={autoProfileId}
        profiles={profiles}
        fullscreen={fullscreen}
        onToggleFullscreen={toggleFullscreen}
        incognito={incognito}
        onIncognito={setIncognito}
        readingCounted={readingCounted}
        bookmarked={bookmarked}
        onToggleBookmark={() => toggleBookmark.mutate(shownPage)}
        stripOpen={stripOpen}
        onToggleStrip={() => setStripOpen((open) => !open)}
        visible={chrome}
        onHold={setChromeHeld}
        onShortcuts={() => setShortcutsOpen(true)}
        pageLabel={shownLast > shownPage ? `${shownPage + 1}-${shownLast + 1}` : `${shownPage + 1}`}
        bookmarkDisabled={false}
        onReveal={() => setChrome(true)}
        serverEnhancing={server !== null}
        enhancedPages={enhancedPages}
        thumbs={thumbs}
        shownTo={shownTo}
      />
      {!atEnd && (
        <ServerEnhanceStatus
          server={server}
          pages={prefs.mode === 'vertical' ? [page] : (spreads[spreadIndex] ?? [page])}
          method={prefs.enhanceMethod}
        />
      )}

      <TapZoneHint
        zones={tapLayout}
        active={prefs.tapZones && zoom === 1 && !(prefs.mode === 'vertical' && !vertical) && !atEnd}
      />

      {atEnd ? (
        <ChapterEnd
          manifest={manifest}
          backTo={cameFromLite ? '/lite' : undefined}
          readingCounted={readingCounted}
          rtl={prefs.direction === 'rtl'}
          onNext={() => void goToChapter(manifest.nextChapterId, true)}
          onStay={() => setAtEnd(false)}
        />
      ) : (
        <div
          ref={surfaceRef}
          className="reader-surface"
          // Continuous mode scrolls one way only, unless the reader has been zoomed past 100%,
          // which is the one case where panning across a page is what was asked for.
          data-scroll={
            prefs.mode === 'vertical' && !(prefs.scale > 100)
              ? 'vertical'
              : undefined
          }
          onClick={onSurfaceClick}
        >
          {prefs.mode === 'vertical' ? (
            <ContinuousView
              urls={urls}
              hidden={hidden}
              page={page}
              onPageChange={setPage}
              seekVersion={seekVersion}
              onPastEnd={continuousPastEnd}
              tracker={stripTracker.current}
              adaptiveScroll={prefs.adaptiveScroll}
              hasNext={manifest.nextChapterId != null}
              fit={prefs.fit}
              scale={prefs.scale}
              gap={prefs.pageGap}
              label={manifest.label}
              tone={tone}
              enhance={enhance}
              enhanceMethod={prefs.enhanceMethod}
              enhanceFallback={prefs.enhanceFallback}
              server={server}
              onStretched={setStretchedPages}
              onEnhanceRange={onEnhanceRange}
            />
          ) : (
            <PagedView
              urls={pagedUrls}
              spread={drawnSpread}
              fit={prefs.fit}
              direction={prefs.direction}
              zoom={zoom}
              scale={prefs.scale}
              label={manifest.label}
              onMeasure={onPageMeasured}
              cropBorders={prefs.cropBorders}
              splitWide={prefs.mode === 'paged' ? prefs.splitWide : 'off'}
              half={half}
              tone={tone}
              enhance={enhance}
              enhanceMethod={prefs.enhanceMethod}
              enhanceFallback={prefs.enhanceFallback}
              server={server}
              preload={preloadPages}
              onStretched={setStretchedPages}
              paper={{
                contentPages: pageCount,
                spreads: drawnSpreads,
                hidden: stripped,
                align: prefs.pageAlign,
                even: prefs.evenPages,
                sheetAspect,
                next: splitting ? null : (drawnSpreads[spreadIndex + 1] ?? null),
                previous: splitting ? null : (drawnSpreads[spreadIndex - 1] ?? null),
                wide,
                double: prefs.mode === 'double',
                onTurn: (forward) => (forward ? next() : previous()),
              }}
            />
          )}
        </div>
      )}

      {stripOpen && (
        <div
          className="reader-strip-wrap"
          data-visible={chrome}
          onMouseEnter={() => setChromeHeld(true)}
          onMouseLeave={() => setChromeHeld(false)}
        >
          <PageStrip
            urls={thumbs}
            page={shownPage}
            bookmarks={bookmarkedPages}
            onSelect={seekToPage}
            rtl={prefs.direction === 'rtl'}
          />
        </div>
      )}

      {/* Not gated on `atEnd`: it self-unmounts after a couple of seconds, and toggling a gate
          would remount it (replaying the flash) every time the end-of-chapter prompt is dismissed. */}
      {prefs.chapterBanner && (
        <ChapterBanner
          key={manifest.chapterId}
          seriesTitle={manifest.seriesTitle}
          label={manifest.label}
          pageCount={manifest.pageCount}
        />
      )}

      {shortcutsOpen && (
        <ShortcutSheet rtl={prefs.direction === 'rtl'} onClose={() => setShortcutsOpen(false)} />
      )}

      {prefs.showPageNumber && !chrome && !atEnd && (
        <div className="reader-page-badge">
          {shownPage + 1} / {manifest.pageCount}
        </div>
      )}
    </div>
  )
}
