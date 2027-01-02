// Proof harness: drives the REAL OmniLink SDK against the Rust server, and
// generates byte-level test vectors from the SDK's own code.
//
// Modes:
//   genfixtures <out.json>
//   vectors     <fixtures.json> <vectors-out.json>
//   e2e         <fixtures.json> <rust-server-binary> <work-dir>
//
// Compiled against omni-link-transport-3.0.0.jar built from OmniLinkSDK
// 0a0607a0. -Xfriend-paths is used only so this harness can reach the SDK's
// internal crypto/codec objects for vector generation; the client path in
// `e2e` uses the SDK's public OmniTcpClient exactly as a consumer would.

import com.omnilink.transport.ClientHello
import com.omnilink.transport.EphemeralKeyPair
import com.omnilink.transport.ExportedJvmIdentity
import com.omnilink.transport.InMemoryPeerTrustStore
import com.omnilink.transport.JvmEcSigningIdentity
import com.omnilink.transport.OmniTcpClient
import com.omnilink.transport.PeerRole
import com.omnilink.transport.PeerTrustRecord
import com.omnilink.transport.ServerHelloUnsigned
import com.omnilink.transport.TransportCrypto
import com.omnilink.transport.TransportJson
import com.omnilink.transport.TransportMessage
import com.omnilink.transport.TransportMessageType
import com.omnilink.transport.TransportTrustLevel
import com.omnilink.transport.BinaryMessageCodec
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.add
import kotlinx.serialization.json.buildJsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import java.io.File
import java.security.KeyFactory
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.spec.ECGenParameterSpec
import java.security.spec.PKCS8EncodedKeySpec
import javax.crypto.KeyAgreement

// ---------------------------------------------------------------- helpers

fun ByteArray.hex(): String = joinToString("") { "%02x".format(it.toInt() and 0xff) }

fun String.unhex(): ByteArray {
    val normalized = lowercase().replace(":", "").replace(" ", "")
    return ByteArray(normalized.length / 2) { normalized.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
}

val plainJson = Json { ignoreUnknownKeys = true; encodeDefaults = false; explicitNulls = false }

fun JsonObject.str(key: String): String = get(key)!!.jsonPrimitive.content
fun JsonObject.obj(key: String): JsonObject = get(key)!!.jsonObject

fun roleOf(value: String): PeerRole = PeerRole.valueOf(value)

fun identityFromJson(json: JsonObject): JvmEcSigningIdentity = JvmEcSigningIdentity.import(
    ExportedJvmIdentity(
        peerId = json.str("peerId"),
        role = roleOf(json.str("role")),
        privateKeyPkcs8Hex = json.str("privateKeyPkcs8Hex"),
        publicKeyX509Hex = json.str("publicKeyX509Hex"),
        platformSignerSha256 = emptySet()
    )
)

fun exportJson(identity: JvmEcSigningIdentity): JsonObject {
    val exported = identity.export()
    return buildJsonObject {
        put("peerId", exported.peerId)
        put("role", exported.role.name)
        put("privateKeyPkcs8Hex", exported.privateKeyPkcs8Hex)
        put("publicKeyX509Hex", exported.publicKeyX509Hex)
    }
}

fun newEphemeral(): KeyPair {
    val generator = KeyPairGenerator.getInstance("EC")
    generator.initialize(ECGenParameterSpec("secp256r1"))
    return generator.generateKeyPair()
}

fun trustedRecord(peerId: String, fingerprint: String): PeerTrustRecord = PeerTrustRecord(
    peerId = peerId,
    publicKeySha256 = fingerprint,
    trustLevel = TransportTrustLevel.FIRST_PARTY,
    inboundCapabilities = setOf("chat.*", "desktop.*"),
    outboundCapabilities = setOf("chat.*", "desktop.*")
)

// ---------------------------------------------------------------- fixtures

fun genFixtures(outPath: String) {
    val server = JvmEcSigningIdentity.generate("omnilink-desktop-rs", PeerRole.DESKTOP)
    val client = JvmEcSigningIdentity.generate("omnidev-android", PeerRole.ANDROID)
    val json = buildJsonObject {
        put("server", exportJson(server))
        put("client", exportJson(client))
        put("serverFingerprint", server.publicKeySha256())
        put("clientFingerprint", client.publicKeySha256())
    }
    File(outPath).writeText(json.toString())
    println("FIXTURES server=${server.peerId} fingerprint=${server.publicKeySha256()}")
    println("FIXTURES client=${client.peerId} fingerprint=${client.publicKeySha256()}")
}

// ---------------------------------------------------------------- vectors

fun generateVectors(fixturesPath: String, outPath: String) {
    val fixtures = plainJson.parseToJsonElement(File(fixturesPath).readText()).jsonObject
    val serverIdentity = identityFromJson(fixtures.obj("server"))
    val clientIdentity = identityFromJson(fixtures.obj("client"))

    val clientNonce = ByteArray(32) { (it + 1).toByte() }
    val serverNonce = ByteArray(32) { (it + 101).toByte() }
    val timestamp = 1_767_225_600_000L // 2026-01-01T00:00:00Z, inside the 5 minute skew window at generation time only

    val clientEphemeral = newEphemeral()
    val serverEphemeral = newEphemeral()

    val clientHello = ClientHello(
        peerId = clientIdentity.peerId,
        role = clientIdentity.role,
        identityPublicKeyHex = clientIdentity.publicKeyEncoded.hex(),
        ephemeralPublicKeyHex = clientEphemeral.public.encoded.hex(),
        nonceHex = clientNonce.hex(),
        timestampEpochMs = timestamp,
        platformSignerSha256 = emptySet()
    )
    val clientHelloBytes = TransportJson.instance.encodeToString(ClientHello.serializer(), clientHello).toByteArray()

    val serverHello = ServerHelloUnsigned(
        peerId = serverIdentity.peerId,
        role = serverIdentity.role,
        identityPublicKeyHex = serverIdentity.publicKeyEncoded.hex(),
        ephemeralPublicKeyHex = serverEphemeral.public.encoded.hex(),
        nonceHex = serverNonce.hex(),
        timestampEpochMs = timestamp,
        platformSignerSha256 = emptySet()
    )
    val serverHelloBytes = TransportJson.instance.encodeToString(ServerHelloUnsigned.serializer(), serverHello).toByteArray()

    val round1Transcript = TransportCrypto.transcriptBytes(clientHelloBytes, serverHelloBytes)
    val serverSignature = serverIdentity.sign(round1Transcript)
    val proofTranscript = TransportCrypto.transcriptBytes(clientHelloBytes, serverHelloBytes, serverSignature)
    val clientProofSignature = clientIdentity.sign(proofTranscript)
    val confirmationDigest = TransportCrypto.serverConfirmationBytes(proofTranscript, clientProofSignature)
    // ECDSA is randomized, so the exact confirmation signature is produced once and reused.
    val confirmationSignature = serverIdentity.sign(confirmationDigest)

    val serverHandshakeResponse = TransportJson.instance.encodeToString(
        com.omnilink.transport.ServerHandshakeResponse.serializer(),
        com.omnilink.transport.ServerHandshakeResponse(
            accepted = true,
            hello = serverHello,
            signatureHex = serverSignature.hex()
        )
    ).toByteArray()

    val finished = TransportJson.instance.encodeToString(
        com.omnilink.transport.HandshakeFinished.serializer(),
        com.omnilink.transport.HandshakeFinished(
            accepted = true,
            confirmationSignatureHex = confirmationSignature.hex()
        )
    ).toByteArray()

    val finishedRejected = TransportJson.instance.encodeToString(
        com.omnilink.transport.HandshakeFinished.serializer(),
        com.omnilink.transport.HandshakeFinished(
            accepted = false,
            rejectionCode = "untrusted_peer",
            rejectionMessage = "Unknown peer 'x' rejected. Pairing code: 000000"
        )
    ).toByteArray()

    // Keys are derived with the SDK's own schedule: the server's ephemeral is
    // "local" here, matching what the Rust server computes.
    val keys = TransportCrypto.deriveSessionKeys(
        localEphemeral = EphemeralKeyPair(serverEphemeral),
        remoteEphemeralPublic = clientEphemeral.public.encoded,
        clientNonce = clientNonce,
        serverNonce = serverNonce,
        transcript = proofTranscript
    )

    val agreement = KeyAgreement.getInstance("ECDH")
    agreement.init(serverEphemeral.private)
    agreement.doPhase(clientEphemeral.public, true)
    val sharedSecret = agreement.generateSecret()

    val message = TransportMessage(
        type = TransportMessageType.RESPONSE,
        capability = "desktop.system.info",
        correlationId = "vec-1",
        metadata = mapOf("k" to "v", "a" to "b"),
        payload = "vector payload \u00e9".toByteArray(Charsets.UTF_8)
    )
    val encodedMessage = BinaryMessageCodec.encode(message)

    val sequence = 1L
    val sessionId = keys.sessionId
    val direction = "server-to-client"
    val aad = "OMNILINK|$sessionId|$direction|$sequence".toByteArray(Charsets.UTF_8)
    val ciphertext = TransportCrypto.encrypt(keys.serverToClientKey, keys.serverNoncePrefix, sequence, aad, encodedMessage)
    val frameLength = 8 + ciphertext.size
    val frame = java.nio.ByteBuffer.allocate(4 + frameLength)
        .putInt(frameLength).putLong(sequence).put(ciphertext).array()

    val pairingCode = TransportCrypto.pairingCode(clientIdentity.publicKeySha256(), serverIdentity.publicKeySha256())
    val ecdsaMessage = "OMNILINK-ECDSA-VECTOR".toByteArray(Charsets.UTF_8)
    val ecdsaSignature = clientIdentity.sign(ecdsaMessage)

    val vectors = buildJsonObject {
        put("identity", buildJsonObject {
            put("peerId", clientIdentity.peerId)
            put("role", clientIdentity.role.name)
            put("privateKeyPkcs8Hex", clientIdentity.export().privateKeyPkcs8Hex)
            put("publicKeyX509Hex", clientIdentity.publicKeyEncoded.hex())
            put("publicKeySha256", clientIdentity.publicKeySha256())
        })
        put("clientHello", buildJsonObject {
            put("json", String(clientHelloBytes, Charsets.UTF_8))
            put("jsonHex", clientHelloBytes.hex())
        })
        put("serverHello", buildJsonObject {
            put("fields", buildJsonObject {
                put("peerId", serverHello.peerId)
                put("role", serverHello.role.name)
                put("identityPublicKeyHex", serverHello.identityPublicKeyHex)
                put("ephemeralPublicKeyHex", serverHello.ephemeralPublicKeyHex)
                put("nonceHex", serverHello.nonceHex)
                put("timestampEpochMs", serverHello.timestampEpochMs)
            })
            put("json", String(serverHelloBytes, Charsets.UTF_8))
            put("jsonHex", serverHelloBytes.hex())
        })
        put("handshakeResponse", buildJsonObject {
            put("signatureHex", serverSignature.hex())
            put("jsonHex", serverHandshakeResponse.hex())
        })
        put("finished", buildJsonObject {
            put("confirmationSignatureHex", confirmationSignature.hex())
            put("jsonHex", finished.hex())
        })
        put("finishedRejected", buildJsonObject {
            put("jsonHex", finishedRejected.hex())
        })
        put("transcript", buildJsonObject {
            put("serverSignatureHex", serverSignature.hex())
            put("round1Hex", round1Transcript.hex())
            put("round1Sha256", TransportCrypto.transcriptBytes(clientHelloBytes, serverHelloBytes).let { sha256Hex(it) })
            put("proofHex", proofTranscript.hex())
            put("clientProofSignatureHex", clientProofSignature.hex())
            put("confirmationDigestHex", confirmationDigest.hex())
        })
        put("ecdh", buildJsonObject {
            put("clientEphemeralPkcs8Hex", clientEphemeral.private.encoded.hex())
            put("clientEphemeralX509Hex", clientEphemeral.public.encoded.hex())
            put("serverEphemeralPkcs8Hex", serverEphemeral.private.encoded.hex())
            put("serverEphemeralX509Hex", serverEphemeral.public.encoded.hex())
            put("sharedSecretHex", sharedSecret.hex())
        })
        put("keys", buildJsonObject {
            put("clientNonceHex", clientNonce.hex())
            put("serverNonceHex", serverNonce.hex())
            put("clientToServerKeyHex", keys.clientToServerKey.hex())
            put("serverToClientKeyHex", keys.serverToClientKey.hex())
            put("clientNoncePrefixHex", keys.clientNoncePrefix.hex())
            put("serverNoncePrefixHex", keys.serverNoncePrefix.hex())
            put("sessionId", sessionId)
        })
        put("message", buildJsonObject {
            put("type", message.type.name)
            put("capability", message.capability)
            put("correlationId", message.correlationId)
            put("metadata", buildJsonObject {
                message.metadata.forEach { (k, v) -> put(k, v) }
            })
            put("payloadHex", message.payload.hex())
            put("encodedHex", encodedMessage.hex())
        })
        put("frame", buildJsonObject {
            put("keyHex", keys.serverToClientKey.hex())
            put("noncePrefixHex", keys.serverNoncePrefix.hex())
            put("sequence", sequence)
            put("sessionId", sessionId)
            put("direction", direction)
            put("aadHex", aad.hex())
            put("plaintextHex", encodedMessage.hex())
            put("ciphertextHex", ciphertext.hex())
            put("frameHex", frame.hex())
        })
        put("pairing", buildJsonObject {
            put("clientFingerprint", clientIdentity.publicKeySha256())
            put("serverFingerprint", serverIdentity.publicKeySha256())
            put("code", pairingCode)
        })
        put("ecdsa", buildJsonObject {
            put("messageHex", ecdsaMessage.hex())
            put("signatureDerHex", ecdsaSignature.hex())
        })
    }
    File(outPath).writeText(vectors.toString())
    println("VECTORS written to $outPath")
    println("VECTORS sessionId=$sessionId clientToServer=${keys.clientToServerKey.hex()}")
}

fun sha256Hex(bytes: ByteArray): String =
    java.security.MessageDigest.getInstance("SHA-256").digest(bytes).hex()

// ---------------------------------------------------------------- end to end

fun endToEnd(fixturesPath: String, serverBinary: String, workDir: String) {
    val fixtures = plainJson.parseToJsonElement(File(fixturesPath).readText()).jsonObject
    val serverIdentity = identityFromJson(fixtures.obj("server"))
    val clientIdentity = identityFromJson(fixtures.obj("client"))
    val serverFingerprint = serverIdentity.publicKeySha256()
    val clientFingerprint = clientIdentity.publicKeySha256()

    val configPath = "$workDir/rust-server-config.json"
    val serverConfig = buildJsonObject {
        put("bind", "127.0.0.1")
        put("port", 0)
        put("identity", buildJsonObject {
            put("peerId", serverIdentity.peerId)
            put("role", serverIdentity.role.name)
            put("privateKeyPkcs8Hex", serverIdentity.export().privateKeyPkcs8Hex)
            put("platformSignerSha256", buildJsonArray { })
        })
        put("trustedPeers", buildJsonArray {
            add(buildJsonObject {
                put("peerId", clientIdentity.peerId)
                put("publicKeySha256", clientFingerprint)
                put("trustLevel", "FIRST_PARTY")
                put("inboundCapabilities", buildJsonArray { add("chat.*"); add("desktop.*") })
                put("outboundCapabilities", buildJsonArray { add("chat.*"); add("desktop.*") })
            })
        })
    }
    File(configPath).writeText(serverConfig.toString())

    val process = ProcessBuilder(serverBinary, "serve", "--config", configPath)
        .redirectErrorStream(true)
        .start()
    val serverLines = java.util.Collections.synchronizedList(mutableListOf<String>())
    Thread {
        try {
            process.inputStream.bufferedReader().forEachLine { line ->
                serverLines.add(line)
                println("[rust] $line")
            }
        } catch (_: Exception) {
        }
    }.apply { isDaemon = true; start() }

    var port = -1
    val deadline = System.currentTimeMillis() + 15_000
    while (port < 0 && System.currentTimeMillis() < deadline) {
        synchronized(serverLines) {
            serverLines.firstOrNull { it.startsWith("LISTENING ") }
                ?.let { port = it.removePrefix("LISTENING ").trim().toInt() }
        }
        if (port < 0) Thread.sleep(50)
    }
    check(port > 0) { "Rust server did not report a listening port" }

    val trustStore = InMemoryPeerTrustStore(listOf(trustedRecord(serverIdentity.peerId, serverFingerprint)))
    val session = OmniTcpClient.connect("127.0.0.1", port, clientIdentity, trustStore)
    println("[kotlin] handshake complete sessionId=${session.sessionId} remotePeer=${session.remotePeerId} role=${session.remoteRole}")

    session.send(
        TransportMessage(
            type = TransportMessageType.REQUEST,
            capability = "desktop.system.info",
            correlationId = "req-1",
            metadata = mapOf("client" to "omnidev-android"),
            payload = "hello from the SDK client".toByteArray()
        )
    )
    println("[kotlin] TX REQUEST desktop.system.info correlationId=req-1")

    val response = session.receive()
    println("[kotlin] RX ${response.type} capability=${response.capability} correlationId=${response.correlationId} payload=${String(response.payload)}")

    val serverRequest = session.receive()
    println("[kotlin] RX ${serverRequest.type} capability=${serverRequest.capability} correlationId=${serverRequest.correlationId} metadata=${serverRequest.metadata} payload=${String(serverRequest.payload)}")

    session.send(
        TransportMessage(
            type = TransportMessageType.RESPONSE,
            capability = serverRequest.capability,
            correlationId = serverRequest.correlationId,
            metadata = emptyMap(),
            payload = "pong from the SDK client".toByteArray()
        )
    )
    println("[kotlin] TX RESPONSE chat.echo correlationId=${serverRequest.correlationId}")

    Thread.sleep(600)
    session.close()
    Thread.sleep(800)
    process.destroy()

    var failures = 0
    fun check(name: String, condition: Boolean, detail: String) {
        if (condition) {
            println("PASS $name")
        } else {
            failures++
            println("FAIL $name: $detail")
        }
    }

    check("client received RESPONSE", response.type == TransportMessageType.RESPONSE, "got ${response.type}")
    check("response capability matches", response.capability == "desktop.system.info", response.capability)
    check("response correlation id matches", response.correlationId == "req-1", response.correlationId.toString())
    check(
        "response payload came from the Rust server",
        String(response.payload).contains("\"server\":\"rust\""),
        String(response.payload)
    )
    check("server sent its own REQUEST", serverRequest.type == TransportMessageType.REQUEST, "got ${serverRequest.type}")
    check("server request capability", serverRequest.capability == "chat.echo", serverRequest.capability)
    check("server request payload", String(serverRequest.payload) == "ping from rust server", String(serverRequest.payload))
    check("server request metadata survived the codec", serverRequest.metadata["origin"] == "rust", serverRequest.metadata.toString())

    val serverHandshake = synchronized(serverLines) { serverLines.firstOrNull { it.startsWith("HANDSHAKE ok") } }
    check("rust side reports a completed handshake", serverHandshake != null, "no HANDSHAKE line")
    if (serverHandshake != null) {
        val rustSessionId = serverHandshake.substringAfter("sessionId=").substringBefore(" ")
        check(
            "both sides derived the same session id",
            rustSessionId == session.sessionId,
            "rust=$rustSessionId kotlin=${session.sessionId}"
        )
        println("[kotlin] sessionId agreement: $rustSessionId")
    }
    check(
        "rust side saw the client's answer",
        synchronized(serverLines) { serverLines.any { it == "SERVER_REQUEST_ANSWERED" } },
        "no SERVER_REQUEST_ANSWERED line"
    )
    check(
        "rust side closed the session cleanly",
        synchronized(serverLines) { serverLines.any { it == "SESSION_CLOSED" } },
        "no SESSION_CLOSED line"
    )
    // Negative control: the Rust server pins peers, so an unpinned client must be refused.
    val rejectConfigPath = "$workDir/rust-server-config-reject.json"
    val rejectConfig = buildJsonObject {
        put("bind", "127.0.0.1")
        put("port", 0)
        put("identity", buildJsonObject {
            put("peerId", serverIdentity.peerId)
            put("role", serverIdentity.role.name)
            put("privateKeyPkcs8Hex", serverIdentity.export().privateKeyPkcs8Hex)
            put("platformSignerSha256", buildJsonArray { })
        })
        put("trustedPeers", buildJsonArray { })
    }
    File(rejectConfigPath).writeText(rejectConfig.toString())
    val rejectProcess = ProcessBuilder(serverBinary, "serve", "--config", rejectConfigPath)
        .redirectErrorStream(true)
        .start()
    val rejectLines = java.util.Collections.synchronizedList(mutableListOf<String>())
    Thread {
        try {
            rejectProcess.inputStream.bufferedReader().forEachLine { line ->
                rejectLines.add(line)
                println("[rust-reject] $line")
            }
        } catch (_: Exception) {
        }
    }.apply { isDaemon = true; start() }
    var rejectPort = -1
    val rejectDeadline = System.currentTimeMillis() + 15_000
    while (rejectPort < 0 && System.currentTimeMillis() < rejectDeadline) {
        synchronized(rejectLines) {
            rejectLines.firstOrNull { it.startsWith("LISTENING ") }
                ?.let { rejectPort = it.removePrefix("LISTENING ").trim().toInt() }
        }
        if (rejectPort < 0) Thread.sleep(50)
    }
    check("second rust server started", rejectPort > 0, "no LISTENING line")
    var rejected = false
    var rejectionMessage = ""
    try {
        val unpinned = OmniTcpClient.connect(
            "127.0.0.1",
            rejectPort,
            clientIdentity,
            InMemoryPeerTrustStore(listOf(trustedRecord(serverIdentity.peerId, serverFingerprint)))
        )
        unpinned.close()
    } catch (e: Exception) {
        rejected = true
        rejectionMessage = e.message ?: e.toString()
    }
    check("unpinned client is refused", rejected, "connection unexpectedly succeeded")
    println("[kotlin] rejection received: $rejectionMessage")
    rejectProcess.destroy()

    println("----")
    println("E2E CHECKS complete, failures=$failures")
    if (failures > 0) kotlin.system.exitProcess(1)
}

fun main(args: Array<String>) {
    when (args.getOrNull(0)) {
        "genfixtures" -> genFixtures(args[1])
        "vectors" -> generateVectors(args[1], args[2])
        "e2e" -> endToEnd(args[1], args[2], args[3])
        else -> {
            System.err.println("usage: genfixtures|vectors|e2e ...")
            kotlin.system.exitProcess(2)
        }
    }
}
