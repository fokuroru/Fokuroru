package dev.fokuroru.reader

import dev.fokuroru.reader.data.Download
import dev.fokuroru.reader.data.ReadingItem
import dev.fokuroru.reader.data.SavedSeriesGroups
import dev.fokuroru.reader.data.State
import org.junit.Assert.assertEquals
import org.junit.Test

class SavedSeriesTest {
    private fun row(
        chapterId: Int,
        seriesId: Int,
        title: String,
        state: String = State.DONE,
        bytes: Long = 100,
    ) = Download(
        chapterId = chapterId, seriesId = seriesId, seriesTitle = title, label = "Ch $chapterId", pageCount = 10,
        pagesDone = 10, state = state, bytes = bytes, manifest = null, addedAt = 0, readAt = 0, lastPage = 0,
        completed = false, error = null,
    )

    @Test fun `groups chapters by series and counts the saved ones for the badge`() {
        val groups = SavedSeriesGroups.group(
            listOf(row(1, 7, "Solo"), row(2, 7, "Solo"), row(3, 7, "Solo", State.DOWNLOADING), row(4, 9, "Other")),
        )

        assertEquals(listOf(9, 7), groups.map { it.seriesId })
        assertEquals(1, groups[0].saved)
        assertEquals(2, groups[1].saved)
        assertEquals(1, groups[1].pending)
    }

    @Test fun `only saved chapters add to the size and failed ones are counted apart`() {
        val group = SavedSeriesGroups.group(
            listOf(row(1, 7, "Solo", bytes = 300), row(2, 7, "Solo", State.FAILED, bytes = 50), row(3, 7, "Solo", State.QUEUED, bytes = 0)),
        ).single()

        assertEquals(300L, group.bytes)
        assertEquals(1, group.failed)
        assertEquals(1, group.pending)
        assertEquals(1, group.saved)
    }

    @Test fun `series sort by title ignoring case`() {
        val groups = SavedSeriesGroups.group(listOf(row(1, 1, "banana"), row(2, 2, "Apple"), row(3, 3, "cherry")))

        assertEquals(listOf("Apple", "banana", "cherry"), groups.map { it.title })
    }

    @Test fun `a chapter whose series is not known yet sorts last and shows no title`() {
        val groups = SavedSeriesGroups.group(listOf(row(1, 0, "", State.QUEUED), row(2, 5, "Zeta")))

        assertEquals(listOf(5, 0), groups.map { it.seriesId })
        assertEquals("", groups[1].title)
    }

    @Test fun `the title comes from whichever chapter has one`() {
        val group = SavedSeriesGroups.group(listOf(row(1, 7, "", State.QUEUED), row(2, 7, "Solo"))).single()

        assertEquals("Solo", group.title)
    }

    @Test fun `a series with nothing saved is not listed even when chapters are queued or failed`() {
        val groups = SavedSeriesGroups.group(
            listOf(row(1, 7, "Waiting", State.QUEUED), row(2, 8, "Broken", State.FAILED), row(3, 9, "Kept"), row(4, 9, "Kept", State.DOWNLOADING)),
        )

        assertEquals(listOf(9), SavedSeriesGroups.visible(groups).map { it.seriesId })
    }

    @Test fun `unread counts saved chapters that are not read`() {
        val read = row(2, 7, "Solo").copy(completed = true)
        val group = SavedSeriesGroups.group(listOf(row(1, 7, "Solo"), read, row(3, 7, "Solo", State.QUEUED))).single()

        assertEquals(1, group.unread)
        assertEquals(2, group.saved)
    }

    @Test fun `resume picks the server chapter, else the last read here, else the next unfinished`() {
        val rows = listOf(
            row(1, 7, "S").copy(readAt = 5, completed = true),
            row(2, 7, "S"),
            row(3, 7, "S"),
            row(4, 7, "S", State.QUEUED),
        )
        assertEquals(3, SavedSeriesGroups.resumeChapter(rows, 3))
        assertEquals(2, SavedSeriesGroups.resumeChapter(rows, 4))
        assertEquals(3, SavedSeriesGroups.resumeChapter(rows.map { if (it.chapterId == 3) it.copy(readAt = 9) else it }, null))
        assertEquals(null, SavedSeriesGroups.resumeChapter(rows.map { it.copy(completed = true) }, null))
    }

    @Test fun `reading done here after the server's list was made wins over that list`() {
        val rows = listOf(row(1, 7, "S").copy(readAt = 50, completed = true), row(2, 7, "S").copy(readAt = 90, lastPage = 4), row(3, 7, "S"))
        assertEquals(1, SavedSeriesGroups.resumeChapter(rows, 1, knownAt = 100))
        assertEquals(2, SavedSeriesGroups.resumeChapter(rows, 1, knownAt = 80))
        assertEquals(2, SavedSeriesGroups.continueChapter(rows, since = 80))
        assertEquals(null, SavedSeriesGroups.continueChapter(rows, since = 90))
    }

    @Test fun `a chapter count setting reads as a number, with off as none`() {
        assertEquals(listOf(0, 3, Prefs.ALL_CHAPTERS, 0), listOf("0", "3", "all", "?").map(Prefs::chapterCount))
    }

    @Test fun `saving ahead covers the rails and every other series with chapters here`() {
        fun reading(seriesId: Int, chapterId: Int) = ReadingItem(seriesId, "", null, chapterId, "", 0, 0, 0, true)
        val rows = listOf(
            row(1, 7, "Rail"),
            row(10, 8, "Off the rail").copy(readAt = 5, completed = true), row(11, 8, "Off the rail"),
            row(20, 9, "All read").copy(readAt = 5, completed = true),
            row(30, 0, "", State.QUEUED), row(31, 6, "Nothing saved", State.FAILED),
        )
        assertEquals(mapOf(7 to 2, 8 to 11, 9 to 20), SavedSeriesGroups.topUpFrom(rows, listOf(reading(7, 2), reading(7, 3))))
    }
}
