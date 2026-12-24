package bridge.omni

import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/**
 * What a trusted partner may look at. Every test here is a way a listing could read somewhere it should not:
 * a sibling directory that shares a prefix, a traversal out of the allowed root, a file instead of a folder.
 */
class InsightTest {

    private fun tempRoot(): File {
        val root = File(System.getProperty("java.io.tmpdir"), "insight-" + java.util.UUID.randomUUID())
        check(root.mkdirs()) { "could not make a temporary directory at " + root }
        return root
    }

    @Test
    fun a_folder_inside_an_allowed_root_is_allowed() {
        val root = tempRoot()
        val documents = File(root, "Documents").apply { mkdirs() }
        val inside = File(documents, "reports").apply { mkdirs() }

        // Compared by canonical path: the runner's temporary directory can itself be a link, and comparing
        // File objects compares paths, not the thing they point at.
        assertEquals(inside.canonicalPath, Insight.resolve(inside.absolutePath, listOf(documents))?.canonicalPath)
    }

    @Test
    fun the_root_itself_is_allowed() {
        val root = tempRoot()
        val documents = File(root, "Documents").apply { mkdirs() }
        assertEquals(documents.canonicalPath, Insight.resolve(documents.absolutePath, listOf(documents))?.canonicalPath)
    }

    @Test
    fun a_sibling_with_the_same_prefix_is_not_allowed() {
        // Documents-archive is not inside Documents, and a prefix check that forgets the separator says it is.
        val root = tempRoot()
        val documents = File(root, "Documents").apply { mkdirs() }
        val sibling = File(root, "Documents-archive").apply { mkdirs() }

        assertNull(Insight.resolve(sibling.absolutePath, listOf(documents)))
    }

    @Test
    fun a_traversal_out_of_the_root_is_not_allowed() {
        val root = tempRoot()
        val documents = File(root, "Documents").apply { mkdirs() }
        val outside = File(root, "secrets").apply { mkdirs() }

        assertNull(Insight.resolve(documents.absolutePath + "/../secrets", listOf(documents)))
        assertNull(Insight.resolve(outside.absolutePath, listOf(documents)))
    }

    @Test
    fun a_file_is_not_a_folder() {
        val root = tempRoot()
        val documents = File(root, "Documents").apply { mkdirs() }
        val file = File(documents, "notes.txt").apply { writeText("x") }

        assertNull(Insight.resolve(file.absolutePath, listOf(documents)))
    }

    @Test
    fun an_empty_path_is_refused() {
        val root = tempRoot()
        assertNull(Insight.resolve("", listOf(File(root, "Documents"))))
    }
}
