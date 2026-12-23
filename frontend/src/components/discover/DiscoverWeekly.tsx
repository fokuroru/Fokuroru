import { useQuery } from '@tanstack/react-query'
import { useLingui } from '@lingui/react/macro'
import { IconCalendar } from '@tabler/icons-react'
import { api } from '../../api/client'
import type { RecommendationItem } from '../../api/hooks'
import { SectionHeader } from '../ui/SectionHeader'
import { Rail } from '../ui/Rail'
import { RecommendationCard } from '../ui/DiscoverRail'

interface WeeklyIssue {
  picks: { item: RecommendationItem; reason: { key: string; term: string | null } | null }[]
}

/** This week's picks. Renders nothing until there are some. */
// shortcut: no earlier-weeks browser or seen tracking, port upstream's screen if wanted.
export function DiscoverWeekly({
  enabled,
  seriesIdFor,
  onOpen,
}: {
  enabled: boolean
  seriesIdFor: (item: RecommendationItem) => number | null
  onOpen: (item: RecommendationItem) => void
}) {
  const { t } = useLingui()
  const { data } = useQuery({
    queryKey: ['discover-weekly'],
    queryFn: () => api<WeeklyIssue>('/recommendations/weekly'),
    enabled,
    staleTime: 10 * 60 * 1000,
  })
  if (!data?.picks.length) return null
  const why = (reason: WeeklyIssue['picks'][number]['reason']) => {
    if (reason?.key === 'theme' && reason.term) {
      const term = reason.term
      return t`Matches your interest in ${term}`
    }
    return reason?.key === 'readers' ? t`Readers with a similar shelf read it` : t`Close to your library`
  }
  return (
    <div>
      <SectionHeader icon={IconCalendar} title={t`Discover Weekly`} count={data.picks.length} />
      <Rail>
        {data.picks.map(({ item, reason }) => (
          <div key={item.providerId} className="discover-rail-item">
            <RecommendationCard
              item={item}
              inLibrarySeriesId={seriesIdFor(item)}
              onOpen={onOpen}
              reasonOverride={why(reason)}
            />
          </div>
        ))}
      </Rail>
    </div>
  )
}
