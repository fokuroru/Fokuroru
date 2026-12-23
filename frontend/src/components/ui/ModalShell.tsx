import type { ReactNode } from 'react'
import { Group, Stack, Text } from '@mantine/core'

export function ModalHeading({ title, description }: { title: ReactNode; description?: ReactNode; [extra: string]: unknown }) {
  return (
    <Stack gap={2}>
      <Text fw={600}>{title}</Text>
      {description && (
        <Text size="sm" c="dimmed">
          {description}
        </Text>
      )}
    </Stack>
  )
}

export function ModalNote({ tone, children }: { tone: 'neutral' | 'info' | 'warn'; children: ReactNode }) {
  return (
    <Text size="sm" c={tone === 'warn' ? 'yellow' : 'dimmed'}>
      {children}
    </Text>
  )
}

export function ModalFooter({ children }: { children: ReactNode; [extra: string]: unknown }) {
  return (
    <Group justify="flex-end" gap="sm" mt="md">
      {children}
    </Group>
  )
}
