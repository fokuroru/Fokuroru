import { useState } from 'react'
import {
  ActionIcon,
  Badge,
  Button,
  Card,
  Divider,
  Group,
  MultiSelect,
  Select,
  Stack,
  Switch,
  Text,
  TextInput,
  Tooltip,
} from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { IconChevronDown, IconChevronUp, IconPlus, IconTrash } from '@tabler/icons-react'
import {
  SERIES_TYPES,
  SERIES_TYPE_LABELS,
  useCreateReadingProfile,
  useDeleteReadingProfile,
  useReadingProfiles,
  useUpdateReadingProfile,
  type ReadingProfile,
  type ReadingProfileInput,
} from '../../api/readingProfiles'
import { BACKGROUNDS, DEFAULT_PREFS, type ReaderPrefs } from '../../pages/reader/prefs'
import { useReaderSettings, useSaveReaderSettings } from '../../api/reader'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import TapZoneEditor from '../reader/TapZoneEditor'
import { SettingsHelp } from './SettingsHelp'
import { nativeApp } from '../../lib/nativeApp'
import { SettingsSection } from '../../pages/settings/SettingsSection'
import { useLabel } from '../../i18n-context'
import { Trans, useLingui } from '@lingui/react/macro'
import { msg, t as now } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { SettingsNumberInput } from './SettingsNumberInput'
import { useReportUnsaved } from './SaveButton'
import {
  ENHANCE_FALLBACKS,
  ENHANCE_LEVELS,
  ENHANCE_METHODS,
  ENHANCE_SKIP_TIERS,
  enhanceMethodInfo,
  isServerMethod,
} from '../../pages/reader/enhanceMethods'

const MODE_LABELS: Record<ReaderPrefs['mode'], MessageDescriptor> = {
  auto: msg`Auto`,
  paged: msg`Single page`,
  double: msg`Two pages`,
  vertical: msg`Continuous`,
}

const DIRECTION_LABELS: Record<ReaderPrefs['direction'], MessageDescriptor> = {
  ltr: msg`left to right`,
  rtl: msg`right to left`,
}

const FIT_LABELS: Record<ReaderPrefs['fit'], MessageDescriptor> = {
  width: msg`fit width`,
  height: msg`fit height`,
  screen: msg`fit screen`,
  original: msg`1:1`,
}

/** `renderLabel` comes from the caller's own `useLabel()` so this stays a plain function, not a hook. */
function summarize(prefs: ReaderPrefs, renderLabel: (label: MessageDescriptor) => string): string {
  const parts = [
    renderLabel(MODE_LABELS[prefs.mode]),
    renderLabel(DIRECTION_LABELS[prefs.direction]),
    renderLabel(FIT_LABELS[prefs.fit]),
  ]
  if (prefs.enhance !== 'off') {
    const method = enhanceMethodInfo(prefs.enhanceMethod)
    const levelInfo = ENHANCE_LEVELS.find((l) => l.value === prefs.enhance)
    const level = levelInfo ? renderLabel(levelInfo.label) : prefs.enhance
    const methodLabel = method ? renderLabel(method.label) : prefs.enhanceMethod
    parts.push(now`enhance ${level}, ${methodLabel}`)
  }
  return parts.join(', ')
}

/**
 * The built-in reader's settings: the Default every series falls back to, then the user's named
 * presets and which series types each one is picked for automatically. Default is edited with the
 * same form as a profile, so the two can't drift apart in which options they offer.
 * <p>
 * The type claim is the whole point: a manhwa opens as a continuous left-to-right strip and a manga
 * stays single-page right-to-left with nothing configured per series. A type belongs to at most one
 * profile, so the server refuses a second claimant rather than silently picking one.
 */
export function ReadingProfilesSection() {
  const { t } = useLingui()
  const { data: profiles } = useReadingProfiles()
  const create = useCreateReadingProfile()
  const [creating, setCreating] = useState(false)

  return (
    <SettingsSection
      id="reader"
      title={<Trans>Reader profiles</Trans>}
      description={
        <Trans>Series types no profile covers use Default.</Trans>
      }
      actions={
        <Button
          size="xs"
          variant="light"
          leftSection={<IconPlus size={14} />}
          onClick={() => setCreating((open) => !open)}
        >
          <Trans>New profile</Trans>
        </Button>
      }
    >

      {creating && (
        <ProfileEditor
          key="new"
          // A profile's layout is a deliberate choice, so detection stays off until asked for.
          initial={{ name: '', prefs: { ...DEFAULT_PREFS, autoWebtoon: false }, seriesTypes: [] }}
          taken={(profiles ?? []).flatMap((p) => p.seriesTypes)}
          submitLabel={t`Create`}
          busy={create.isPending}
          onCancel={() => setCreating(false)}
          onSubmit={(input) =>
            create.mutate(input, {
              onSuccess: () => {
                setCreating(false)
                notifications.show({ message: now`Profile created`, color: 'var(--ok)' })
              },
            })
          }
        />
      )}

      <Stack gap="xs" mt={creating ? 'md' : undefined}>
        <DefaultRow />
        {(profiles ?? []).map((profile) => (
          <ProfileRow key={profile.id} profile={profile} all={profiles ?? []} />
        ))}
      </Stack>

      <TapZonesBlock />
    </SettingsSection>
  )
}

/** Where taps go in the reader. Kept per person, and apart for the Android app and for browsers. */
function TapZonesBlock() {
  const { data: settings } = useReaderSettings()
  const [open, setOpen] = useState(false)
  const inApp = nativeApp() !== undefined
  return (
    <>
      <Divider my="md" />
      <Text fw={500} size="sm" mb={4}>
        <Trans>Tap zones</Trans>
      </Text>
      <SettingsHelp mb="xs">
        {inApp ? (
          <Trans>Choose which parts of the page turn it, show the menu or do something else. These are the app's own and don't change your browser's.</Trans>
        ) : (
          <Trans>Choose which parts of the page turn it, show the menu or do something else. These are this browser's own and don't change the Android app's.</Trans>
        )}
      </SettingsHelp>
      <Button variant="default" onClick={() => setOpen(true)}>
        <Trans>Edit tap zones</Trans>
      </Button>
      <TapZoneEditor
        opened={open}
        onClose={() => setOpen(false)}
        direction={settings?.defaults.direction ?? DEFAULT_PREFS.direction}
      />
    </>
  )
}

/** The fallback under every profile. Stored with the reader settings, not as a profile row. */
function DefaultRow() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [open, setOpen] = useState(false)
  const { data: settings } = useReaderSettings()
  const save = useSaveReaderSettings()
  const prefs = settings?.defaults ?? DEFAULT_PREFS
  const name = t`Default`

  return (
    <Card withBorder radius="sm" padding="xs">
      <Group justify="space-between" wrap="nowrap">
        <div style={{ minWidth: 0 }}>
          <Group gap="xs" wrap="nowrap">
            <Text fw={600} fz="sm" truncate>
              {name}
            </Text>
            <Badge size="xs" variant="outline" color="var(--neutral)">
              <Trans>Everything else</Trans>
            </Badge>
          </Group>
          <Text fz="xs" c="var(--ink-3)">
            {summarize(prefs, renderLabel)}
          </Text>
        </div>
        <ActionIcon
          variant="subtle"
          color="var(--neutral)"
          onClick={() => setOpen((value) => !value)}
          aria-label={open ? t`Collapse` : t`Edit profile`}
          disabled={!settings}
        >
          {open ? <IconChevronUp size={16} /> : <IconChevronDown size={16} />}
        </ActionIcon>
      </Group>

      {open && settings && (
        <ProfileEditor
          fixed
          initial={{ name, prefs, seriesTypes: [] }}
          taken={[]}
          submitLabel={t`Save`}
          busy={save.isPending}
          onCancel={() => setOpen(false)}
          onSubmit={(input) =>
            save.mutate(
              { defaults: input.prefs, pushToKavita: settings.pushToKavita },
              { onSuccess: () => notifications.show({ message: now`Saved`, color: 'var(--ok)' }) },
            )
          }
        />
      )}
    </Card>
  )
}

function ProfileRow({ profile, all }: { profile: ReadingProfile; all: ReadingProfile[] }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [open, setOpen] = useState(false)
  const update = useUpdateReadingProfile()
  const remove = useDeleteReadingProfile()
  const [confirming, setConfirming] = useState(false)
  const { name } = profile

  return (
    <Card withBorder radius="sm" padding="xs">
      <Group justify="space-between" wrap="nowrap">
        <div style={{ minWidth: 0 }}>
          <Group gap="xs" wrap="nowrap">
            <Text fw={600} fz="sm" truncate>
              {profile.name}
            </Text>
            {profile.seriesTypes.map((type) => (
              <Badge key={type} size="xs" variant="light">
                {renderLabel(SERIES_TYPE_LABELS[type] ?? type)}
              </Badge>
            ))}
          </Group>
          <Text fz="xs" c="var(--ink-3)">
            {summarize(profile.prefs, renderLabel)}
          </Text>
        </div>
        <Group gap={4} wrap="nowrap">
          <Tooltip label={t`Delete profile`} withArrow>
            <ActionIcon
              variant="subtle"
              color="var(--danger)"
              loading={remove.isPending}
              onClick={() => setConfirming(true)}
              aria-label={t`Delete profile`}
            >
              <IconTrash size={16} />
            </ActionIcon>
          </Tooltip>
          <ActionIcon
            variant="subtle"
            color="var(--neutral)"
            onClick={() => setOpen((value) => !value)}
            aria-label={open ? t`Collapse` : t`Edit profile`}
          >
            {open ? <IconChevronUp size={16} /> : <IconChevronDown size={16} />}
          </ActionIcon>
        </Group>
      </Group>

      {open && (
        <ProfileEditor
          // Remounted on open rather than kept alive hidden, so reopening after a cancel starts
          // from the saved profile instead of the abandoned edit.
          initial={profile}
          // Types claimed elsewhere are removed from the picker so a save can't fail on a clash
          // the user had no way to see.
          taken={all.filter((p) => p.id !== profile.id).flatMap((p) => p.seriesTypes)}
          submitLabel={t`Save`}
          busy={update.isPending}
          onCancel={() => setOpen(false)}
          onSubmit={(input) =>
            update.mutate(
              { id: profile.id, ...input },
              { onSuccess: () => notifications.show({ message: now`Saved`, color: 'var(--ok)' }) },
            )
          }
        />
      )}

      <ConfirmDialog
        opened={confirming}
        onClose={() => setConfirming(false)}
        title={<Trans>Delete {name}?</Trans>}
        confirmLabel={<Trans>Delete profile</Trans>}
        loading={remove.isPending}
        onConfirm={() =>
          remove.mutate(profile.id, {
            onSuccess: () => {
              setConfirming(false)
              notifications.show({ message: now`Deleted "${name}"`, color: 'var(--ok)' })
            },
          })
        }
      >
        <Trans>The profile and its reader settings are removed. This can't be undone.</Trans>
      </ConfirmDialog>
    </Card>
  )
}

function ProfileEditor({
  fixed = false,
  initial,
  taken,
  submitLabel,
  busy,
  onSubmit,
  onCancel,
}: {
  /** The Default row: no name to edit and no series types to claim. */
  fixed?: boolean
  initial: ReadingProfileInput
  /** Series types another profile already covers; offered but disabled. */
  taken: string[]
  submitLabel: string
  busy: boolean
  onSubmit: (input: ReadingProfileInput) => void
  onCancel: () => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [name, setName] = useState(initial.name)
  const [types, setTypes] = useState<string[]>(initial.seriesTypes)
  const [prefs, setPrefs] = useState<ReaderPrefs>(initial.prefs)
  const set = (patch: Partial<ReaderPrefs>) => setPrefs((current) => ({ ...current, ...patch }))
  const [tapEditorOpen, setTapEditorOpen] = useState(false)
  const methodInfo = enhanceMethodInfo(prefs.enhanceMethod)
  useReportUnsaved(
    JSON.stringify({ name, types, prefs }) !==
      JSON.stringify({ name: initial.name, types: initial.seriesTypes, prefs: initial.prefs }),
  )

  return (
    <Stack gap="sm" mt="sm">
      {!fixed && (
        <>
          <TextInput
            label={t`Name`}
            value={name}
            maxLength={60}
            onChange={(e) => setName(e.currentTarget.value)}
          />

          <MultiSelect
            label={t`Applies automatically to`}
            description={t`Leave empty to use this profile only on series you pin it to.`}
            value={types}
            onChange={setTypes}
            data={SERIES_TYPES.map((type) => {
              const typeLabel = renderLabel(SERIES_TYPE_LABELS[type])
              return {
                value: type,
                label: taken.includes(type) ? t`${typeLabel} (another profile)` : typeLabel,
                disabled: taken.includes(type),
              }
            })}
          />
        </>
      )}

      <Group grow align="flex-start">
        <Select
          label={t`Layout`}
          allowDeselect={false}
          value={prefs.mode}
          onChange={(value) => value && set({ mode: value as ReaderPrefs['mode'] })}
          data={[
            { value: 'auto', label: t`Auto (two pages on wide screens)` },
            { value: 'paged', label: t`Single page` },
            { value: 'double', label: t`Two pages side by side` },
            { value: 'vertical', label: t`Continuous vertical (webtoon)` },
          ]}
        />
        <Select
          label={t`Direction`}
          allowDeselect={false}
          value={prefs.direction}
          onChange={(value) => value && set({ direction: value as ReaderPrefs['direction'] })}
          data={[
            { value: 'rtl', label: t`Right to left (manga)` },
            { value: 'ltr', label: t`Left to right` },
          ]}
        />
        <Select
          label={t`Navigation`}
          description={t`Vertical scrolls down through a tall page before turning it, for long strips.`}
          allowDeselect={false}
          value={prefs.navigation}
          onChange={(value) => value && set({ navigation: value as ReaderPrefs['navigation'] })}
          data={[
            { value: 'auto', label: t`Automatic (vertical in continuous)` },
            { value: 'horizontal', label: t`Horizontal (turn pages)` },
            { value: 'vertical', label: t`Vertical (scroll down)` },
          ]}
        />
        <Select
          label={t`Page fit`}
          allowDeselect={false}
          value={prefs.fit}
          onChange={(value) => value && set({ fit: value as ReaderPrefs['fit'] })}
          data={[
            { value: 'height', label: t`Fit height` },
            { value: 'width', label: t`Fit width` },
            { value: 'screen', label: t`Fit screen` },
            { value: 'original', label: t`Original size (1:1)` },
          ]}
        />
        {prefs.fit === 'original' && (
          <SettingsNumberInput
            label={t`Scale`}
            suffix="%"
            min={25}
            max={400}
            step={5}
            value={prefs.scale}
            onChange={(value) => set({ scale: value })}
          />
        )}
      </Group>

      <Group grow align="flex-start">
        <Select
          label={t`Background`}
          allowDeselect={false}
          value={prefs.background === BACKGROUNDS.oled ? 'oled' : 'dark'}
          onChange={(value) =>
            set({ background: value === 'oled' ? BACKGROUNDS.oled : BACKGROUNDS.dark })
          }
          data={[
            { value: 'dark', label: t`Dark` },
            { value: 'oled', label: t`OLED black` },
          ]}
        />
        <SettingsNumberInput
          label={t`Dim`}
          suffix="%"
          min={0}
          max={80}
          step={5}
          value={prefs.dim}
          onChange={(value) => set({ dim: value })}
        />
        <Select
          label={t`Colour filter`}
          allowDeselect={false}
          value={prefs.filter}
          onChange={(value) => value && set({ filter: value as ReaderPrefs['filter'] })}
          data={[
            { value: 'none', label: t`None` },
            { value: 'grayscale', label: t`Grayscale` },
            { value: 'sepia', label: t`Sepia` },
            { value: 'invert', label: t`Invert` },
          ]}
        />
        <SettingsNumberInput
          label={t`Page gap`}
          description={t`Continuous layout only.`}
          min={0}
          max={64}
          value={prefs.pageGap}
          onChange={(value) => set({ pageGap: value })}
        />
        <SettingsNumberInput
          label={t`Preload`}
          description={t`Pages fetched ahead.`}
          min={0}
          max={10}
          value={prefs.preload}
          onChange={(value) => set({ preload: value })}
        />
      </Group>

      <Group grow align="flex-start">
        <Select
          label={t`Wide pages`}
          description={t`Single page layout only.`}
          allowDeselect={false}
          value={prefs.splitWide}
          onChange={(value) => value && set({ splitWide: value as ReaderPrefs['splitWide'] })}
          data={[
            { value: 'off', label: t`Show whole` },
            { value: 'split', label: t`Split into two pages` },
            { value: 'rotate', label: t`Rotate to fit` },
          ]}
        />
      </Group>

      <Group grow align="flex-start">
        <Select
          label={t`Page position`}
          description={t`Single page layout only.`}
          allowDeselect={false}
          value={prefs.pageAlign}
          onChange={(value) => value && set({ pageAlign: value as ReaderPrefs['pageAlign'] })}
          data={[
            { value: 'left', label: t`Left` },
            { value: 'center', label: t`Centre` },
            { value: 'right', label: t`Right` },
          ]}
        />
        <Select
          label={t`Short pages`}
          description={t`Pages shorter than the chapter's tallest.`}
          allowDeselect={false}
          value={prefs.evenPages}
          onChange={(value) => value && set({ evenPages: value as ReaderPrefs['evenPages'] })}
          data={[
            { value: 'stretch', label: t`Stretch to match` },
            { value: 'enlarge', label: t`Enlarge and crop` },
            { value: 'off', label: t`Leave as is` },
          ]}
        />
      </Group>

      <Group grow align="flex-start">
        <Select
          label={t`Enhance`}
          description={t`Sharpen soft pages. Auto does it only when a page is shown larger than its source or looks blurry.`}
          allowDeselect={false}
          value={prefs.enhance}
          onChange={(value) => value && set({ enhance: value as ReaderPrefs['enhance'] })}
          data={ENHANCE_LEVELS.map((level) => ({ value: level.value, label: renderLabel(level.label) }))}
        />
        {prefs.enhance !== 'off' && (
          <Select
            label={t`Method`}
            description={
              isServerMethod(prefs.enhanceMethod)
                ? t`Server methods apply only when the admin has enabled them; otherwise the fallback is used.`
                : methodInfo && renderLabel(methodInfo.hint)
            }
            allowDeselect={false}
            value={prefs.enhanceMethod}
            onChange={(value) => value && set({ enhanceMethod: value as ReaderPrefs['enhanceMethod'] })}
            data={ENHANCE_METHODS.map((m) => ({ value: m.id, label: renderLabel(m.label) }))}
          />
        )}
      </Group>
      {prefs.enhance !== 'off' && (
        <MultiSelect
          label={t`Don't enhance`}
          description={t`Chapters whose file has one of these qualities are shown as they are. A digital volume is usually clean already.`}
          placeholder={t`Every quality is enhanced`}
          value={prefs.enhanceSkipTiers}
          onChange={(value) => set({ enhanceSkipTiers: value as ReaderPrefs['enhanceSkipTiers'] })}
          data={ENHANCE_SKIP_TIERS.map((tier) => ({ value: tier.value, label: renderLabel(tier.label) }))}
        />
      )}
      {prefs.enhance !== 'off' && isServerMethod(prefs.enhanceMethod) && (
        <Select
          label={t`Fallback`}
          description={t`Shown on this device until the server's page is ready, and whenever the server can't be used.`}
          allowDeselect={false}
          value={prefs.enhanceFallback}
          onChange={(value) => value && set({ enhanceFallback: value as ReaderPrefs['enhanceFallback'] })}
          data={ENHANCE_FALLBACKS.map((f) => ({ value: f.value, label: renderLabel(f.label) }))}
        />
      )}

      <Switch
        size="sm"
        label={t`Crop borders`}
        description={t`Not in Continuous layout.`}
        checked={prefs.cropBorders}
        onChange={(e) => set({ cropBorders: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={t`Open webtoon chapters in Continuous layout`}
        description={t`When most pages are very tall.`}
        checked={prefs.autoWebtoon}
        onChange={(e) => set({ autoWebtoon: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={t`Smooth scrolling`}
        description={t`Glide through vertical navigation's steps instead of jumping.`}
        checked={prefs.smoothScroll}
        onChange={(e) => set({ smoothScroll: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={t`Hide credit pages`}
        description={t`Leave out credit and recruitment pages that repeat at the start or end of chapters.`}
        checked={prefs.hideCredits}
        onChange={(e) => set({ hideCredits: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={t`Adaptive scrolling`}
        description={t`In Continuous, screen turns look for gaps between panels.`}
        checked={prefs.adaptiveScroll}
        onChange={(e) => set({ adaptiveScroll: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={t`Advance to the next chapter at the end`}
        checked={prefs.autoNextChapter}
        onChange={(e) => set({ autoNextChapter: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={t`Tap zones (click the page edges to turn), paged layouts only`}
        checked={prefs.tapZones}
        onChange={(e) => set({ tapZones: e.currentTarget.checked })}
      />
      {prefs.tapZones && (
        <>
          <Button size="xs" variant="default" w="fit-content" onClick={() => setTapEditorOpen(true)}>
            <Trans>Edit tap zones</Trans>
          </Button>
          <TapZoneEditor opened={tapEditorOpen} onClose={() => setTapEditorOpen(false)} direction={prefs.direction} />
        </>
      )}
      <Switch
        size="sm"
        label={t`Show page number`}
        checked={prefs.showPageNumber}
        onChange={(e) => set({ showPageNumber: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={t`Keep the screen awake while reading`}
        description={t`Needs HTTPS or localhost.`}
        checked={prefs.keepAwake}
        onChange={(e) => set({ keepAwake: e.currentTarget.checked })}
      />
      <Switch
        size="sm"
        label={t`Flash the chapter name on chapter change`}
        checked={prefs.chapterBanner}
        onChange={(e) => set({ chapterBanner: e.currentTarget.checked })}
      />

      <Group justify="flex-end" gap="xs">
        <Button size="xs" variant="subtle" color="var(--neutral)" onClick={onCancel}>
          <Trans>Cancel</Trans>
        </Button>
        <Button
          size="xs"
          loading={busy}
          disabled={!fixed && name.trim().length === 0}
          onClick={() => onSubmit({ name: name.trim(), prefs, seriesTypes: types })}
        >
          {submitLabel}
        </Button>
      </Group>
    </Stack>
  )
}
