// Original synthetic fixture adapted from Yomifold's Pass 20/22 local audit.
// Uses actual pinned Mihon-compatible HttpSource ABI. Explicitly uses the
// probe transport instead of the production Injekt NetworkHelper.
package org.mangaorganizer.audit.fixture

import eu.kanade.tachiyomi.source.model.FilterList
import eu.kanade.tachiyomi.source.model.MangasPage
import eu.kanade.tachiyomi.source.model.Page
import eu.kanade.tachiyomi.source.model.SChapter
import eu.kanade.tachiyomi.source.model.SManga
import eu.kanade.tachiyomi.source.online.HttpSource
import okhttp3.Headers
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import org.yomifold.probe.FixtureTransport

class SyntheticSource : HttpSource() {
    override val id=7200000000000000123L
    override val name="Yomifold Synthetic APK"
    override val lang="en"
    override val baseUrl="http://127.0.0.1:14569"
    override val supportsLatest=false
    override val client: OkHttpClient get()=FixtureTransport.client
    override fun headersBuilder()=Headers.Builder().add("User-Agent","YomifoldSynthetic")
    private fun manga()=SManga.create().apply { title="Synthetic Audit Work"; url="/fixture.html"; author="Fixture Author"; artist="Fixture Artist"; description="Synthetic fixture only"; genre="Synthetic"; thumbnail_url="$baseUrl/001.png"; status=1; initialized=true }
    override fun searchMangaRequest(page:Int, query:String, filters:FilterList): Request=Request.Builder().url("$baseUrl/fixture.html").build()
    override fun searchMangaParse(response:Response): MangasPage { response.use { check(it.body!!.string()=="fixture") }; return MangasPage(listOf(manga()),false) }
    override fun mangaDetailsParse(response:Response): SManga { response.use { check(it.body!!.string()=="fixture") }; return manga() }
    override fun chapterListParse(response:Response): List<SChapter> { response.use { check(it.body!!.string()=="fixture") }; return listOf(SChapter.create().apply { name="Chapter 12.5"; url="/chapter.html"; chapter_number=12.5f; scanlator="Synthetic fixture" }) }
    override fun pageListParse(response:Response): List<Page> { response.use { check(it.body!!.string()=="chapter") }; return listOf(Page(0,imageUrl="$baseUrl/001.png")) }
}
