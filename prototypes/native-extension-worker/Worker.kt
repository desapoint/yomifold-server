// Original Yomifold feasibility worker. Depends on pinned upstream ABI only;
// does not launch the Suwayomi application or use its database.
package org.yomifold.probe

import com.googlecode.d2j.dex.Dex2jar
import com.googlecode.d2j.reader.MultiDexFileReader
import com.googlecode.dex2jar.tools.BaksmaliBaseDexExceptionHandler
import eu.kanade.tachiyomi.source.CatalogueSource
import eu.kanade.tachiyomi.source.model.SManga
import eu.kanade.tachiyomi.source.model.SChapter
import kotlinx.serialization.json.*
import okhttp3.*
import okhttp3.ResponseBody.Companion.toResponseBody
import okhttp3.MediaType.Companion.toMediaType
import java.net.URLClassLoader
import java.nio.file.Files
import java.nio.file.Path
import java.util.Base64

private val codec = Json
private val input = System.`in`.bufferedReader()
private val protocol = System.out
private fun line(value: JsonObject) { protocol.println(value.toString()); protocol.flush() }
private fun request(): JsonObject = codec.parseToJsonElement(input.readLine() ?: error("Protocol closed")).jsonObject
private fun field(obj: JsonObject, key: String): String = obj.getValue(key).jsonPrimitive.content

// Probe fixture only: an interceptor transports each HTTP request to the host's
// bounded, allowlisted fixture broker over the existing pipes. No direct socket.
object FixtureTransport {
    val client: OkHttpClient = OkHttpClient.Builder().addInterceptor { chain ->
        val req = chain.request()
        line(buildJsonObject { put("type", "http"); put("method", req.method); put("url", req.url.toString()) })
        val response = request()
        check(field(response,"type") == "http-result")
        val body = Base64.getDecoder().decode(field(response,"body"))
        check(body.size <= 131072)
        Response.Builder().request(req).protocol(Protocol.HTTP_1_1)
            .code(field(response,"status").toInt()).message("fixture broker")
            .body(body.toResponseBody(field(response,"contentType").toMediaType())).build()
    }.followRedirects(false).followSslRedirects(false).build()
}

@Suppress("DEPRECATION")
fun main(args: Array<String>) {
    require(args.size == 3)
    System.setOut(System.err)
    val apk = Path.of(args[0])
    val className = args[1]
    require(className == "org.mangaorganizer.audit.fixture.SyntheticSource") // no general loader in prototype
    val jar = Path.of("/work/converted.jar")
    val handler = BaksmaliBaseDexExceptionHandler()
    Dex2jar.from(MultiDexFileReader.open(Files.readAllBytes(apk))).withExceptionHandler(handler)
        .skipDebug(true).computeFrames(true).to(jar)
    check(!handler.hasException()) { "DEX conversion failed" }
    URLClassLoader(arrayOf(jar.toUri().toURL()), FixtureTransport::class.java.classLoader).use { loader ->
        val source = Class.forName(className, false, loader).getDeclaredConstructor().newInstance() as CatalogueSource
        line(buildJsonObject { put("type","ready"); put("sourceId",source.id.toString()); put("name",source.name); put("language",source.lang) })
        while (true) {
            val cmd = request()
            when (field(cmd,"op")) {
                "search" -> {
                    val result = source.fetchSearchManga(1,field(cmd,"query"),source.getFilterList()).toBlocking().single()
                    line(buildJsonObject { put("type","result"); put("manga",buildJsonArray { result.mangas.forEach { m -> add(buildJsonObject { put("id",m.url); put("title",m.title) }) } }) })
                }
                "details" -> {
                    val m = SManga.create().apply { url = field(cmd,"mangaId") }
                    val details=source.fetchMangaDetails(m).toBlocking().single()
                    line(buildJsonObject { put("type","result"); put("title",details.title); put("id",details.url); put("author",details.author ?: ""); put("artist",details.artist ?: ""); put("description",details.description ?: ""); put("status",details.status); put("genre",details.genre ?: ""); put("cover",details.thumbnail_url ?: "") })
                }
                "chapters" -> {
                    val m=SManga.create().apply { url=field(cmd,"mangaId") }
                    val list=source.fetchChapterList(m).toBlocking().single()
                    line(buildJsonObject { put("type","result"); put("chapters",buildJsonArray { list.forEach { c -> add(buildJsonObject { put("id",c.url); put("name",c.name); put("number",c.chapter_number.toString()); put("scanlator",c.scanlator ?: "") }) } }) })
                }
                "pages" -> {
                    val c=SChapter.create().apply { url=field(cmd,"chapterId") }
                    val pages=source.fetchPageList(c).toBlocking().single()
                    line(buildJsonObject { put("type","result"); put("pages",buildJsonArray { pages.forEach { p -> add(buildJsonObject { put("index",p.index); put("imageUrl",p.imageUrl ?: "") }) } }) })
                }
                "probe-isolation" -> {
                    val noSecret=runCatching { Files.readAllBytes(Path.of("/host-secret-marker")) }.isFailure
                    val noOutside=runCatching { Files.readAllBytes(Path.of(args[2])) }.isFailure
                    val noNetwork=runCatching { java.net.Socket().use { it.connect(java.net.InetSocketAddress("127.0.0.1",14569),500) } }.isFailure
                    line(buildJsonObject { put("type","result"); put("secretUnreadable",noSecret); put("hostPathUnreadable",noOutside); put("directSocketDenied",noNetwork) })
                }
                "stop" -> { line(buildJsonObject { put("type","result"); put("stopped",true) }); return }
                else -> error("Unsupported operation")
            }
        }
    }
}
