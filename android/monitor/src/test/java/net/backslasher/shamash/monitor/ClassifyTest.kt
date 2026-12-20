package net.backslasher.shamash.monitor

import java.io.IOException
import java.net.SocketException
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import javax.net.ssl.SSLHandshakeException
import org.junit.Assert.assertEquals
import org.junit.Test

class ClassifyTest {
    private fun kind(e: Exception) = classifyFailure(e).kind

    @Test fun noDnsIsNoInternet() = assertEquals(ErrorKind.NO_INTERNET, kind(UnknownHostException("shamash.fort.backslasher.net")))
    @Test fun connectTimeoutIsNoInternet() = assertEquals(ErrorKind.NO_INTERNET, kind(SocketTimeoutException("failed to connect to /1.2.3.4")))
    @Test fun resetDuringHandshakeIsCertRejected() = assertEquals(ErrorKind.CERT_REJECTED, kind(SocketException("Connection reset")))
    @Test fun handshakeFailureIsCertRejected() = assertEquals(ErrorKind.CERT_REJECTED, kind(SSLHandshakeException("alert: certificate required")))
    @Test fun otherIoIsNoInternet() = assertEquals(ErrorKind.NO_INTERNET, kind(IOException("unexpected end of stream")))
}
