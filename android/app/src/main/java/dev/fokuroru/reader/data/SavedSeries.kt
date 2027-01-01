package dev.fokuroru.reader.data

/** One series' saved chapters, as the saved-chapters grid shows it. */
data class SavedSeries(
    val seriesId: Int,
    /** Empty until a queued chapter's manifest has been read, which is when its series becomes known. */
    val title: String,
    /** Chapters on the device and readable: the number on the badge. */
    val saved: Int,
    val pending: Int,
    val failed: Int,
    /** Saved chapters not yet read. */
    val unread: Int,
    val bytes: Long,
)

object SavedSeriesGroups {
    /** One entry per series, by title, with series not yet known (queued, nothing read yet) last. */
    fun group(rows: List<Download>): List<SavedSeries> =
        rows.groupBy { it.seriesId }
            .map { (seriesId, chapters) ->
                SavedSeries(
                    seriesId = seriesId,
                    title = chapters.firstOrNull { it.seriesTitle.isNotEmpty() }?.seriesTitle.orEmpty(),
                    saved = chapters.count { it.state == State.DONE },
                    pending = chapters.count { it.state == State.QUEUED || it.state == State.DOWNLOADING },
                    failed = chapters.count { it.state == State.FAILED },
                    unread = chapters.count { it.state == State.DONE && !it.completed },
                    bytes = chapters.filter { it.state == State.DONE }.sumOf { it.bytes },
                )
            }
            .sortedWith(
                compareBy<SavedSeries> { it.title.isEmpty() }
                    .thenBy(String.CASE_INSENSITIVE_ORDER) { it.title }
                    .thenBy { it.seriesId },
            )

    /** What the grid lists: a series with nothing saved has nothing to open, whatever is queued or failed for it. */
    fun visible(groups: List<SavedSeries>): List<SavedSeries> = groups.filter { it.saved > 0 }

    /**
     * The saved chapter to reopen a series at: the server's last known chapter when it is on the device and
     * nothing was read here since the server said so ([knownAt]), else the last one read here if unfinished, else the next unfinished saved chapter after it.
     * shortcut: chapter ids stand in for reading order, which holds for chapters added in order.
     */
    fun resumeChapter(rows: List<Download>, lastKnown: Int?, knownAt: Long = Long.MAX_VALUE): Int? {
        val done = rows.filter { it.state == State.DONE }.sortedBy { it.chapterId }
        val last = done.filter { it.readAt > 0 }.maxByOrNull { it.readAt }
        if (lastKnown != null && done.any { it.chapterId == lastKnown } && (last?.readAt ?: 0) <= knownAt) return lastKnown
        if (last != null && !last.completed) return last.chapterId
        val after = last?.chapterId ?: Int.MIN_VALUE
        return done.firstOrNull { !it.completed && it.chapterId > after }?.chapterId
    }

    /** Where to go on reading when a saved chapter was read here after [since], which the server's list then does not show. */
    fun continueChapter(rows: List<Download>, since: Long): Int? {
        val last = rows.filter { it.state == State.DONE && it.readAt > since }.maxByOrNull { it.readAt } ?: return null
        return resumeChapter(rows.filter { it.seriesId == last.seriesId }, null)
    }

    /** Series id to the chapter to start saving ahead from, for each series on the reading rails and each other series with chapters saved here. */
    fun topUpFrom(rows: List<Download>, reading: List<ReadingItem>): Map<Int, Int> {
        val listed = reading.distinctBy { it.seriesId }
        val ids = listed.map { it.seriesId }.toSet()
        val others = rows.filter { it.state == State.DONE && it.seriesId > 0 && it.seriesId !in ids }.groupBy { it.seriesId }.values
        return listed.associate { it.seriesId to it.chapterId } +
            others.associate { chapters -> chapters.first().seriesId to (resumeChapter(chapters, null) ?: chapters.maxOf { it.chapterId }) }
    }
}
