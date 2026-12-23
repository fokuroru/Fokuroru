import type { ReactNode } from 'react'
import { Button, Stack, Text } from '@mantine/core'
import { Trans } from '@lingui/react/macro'
import { errorText } from '../../api/errorText'

export function listState(query: { isError: boolean; data?: unknown }): 'pending' | 'error' | 'offline' | 'empty' | 'ready' {
  if (query.data === undefined) return query.isError ? 'error' : 'pending'
  return Array.isArray(query.data) && query.data.length === 0 ? 'empty' : 'ready'
}

export function ListError({ title, error, onRetry }: { title: ReactNode; error: unknown; onRetry: () => unknown }) {
  return (
    <Stack align="flex-start" gap="xs">
      <Text fw={600}>{title}</Text>
      <Text size="sm" c="dimmed">
        {errorText(error)}
      </Text>
      <Button variant="light" size="xs" onClick={() => void onRetry()}>
        <Trans>Try again</Trans>
      </Button>
    </Stack>
  )
}
