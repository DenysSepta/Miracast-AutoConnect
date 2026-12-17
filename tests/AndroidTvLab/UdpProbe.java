package dev.miracast.lab;

import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.CountDownLatch;

/** Executed by the lab's ADB shell in the guest. Both sockets bind exclusively to guest loopback. */
public final class UdpProbe {
    public static void main(String[] args) throws Exception {
        InetAddress local = InetAddress.getByName("127.0.0.1");
        CountDownLatch ready = new CountDownLatch(2);
        for (int port : new int[]{48761, 7250}) {
            DatagramSocket socket = new DatagramSocket(port, local);
            Thread worker = new Thread(() -> {
                byte[] bytes = new byte[512];
                ready.countDown();
                try {
                    while (true) {
                        DatagramPacket packet = new DatagramPacket(bytes, bytes.length);
                        socket.receive(packet);
                        if (packet.getAddress().equals(local)) {
                            System.out.println(port + " " + new String(bytes, 0, packet.getLength(), StandardCharsets.US_ASCII));
                        }
                    }
                } catch (Exception ex) {
                    System.err.println(ex);
                    System.exit(2);
                }
            });
            worker.setDaemon(true);
            worker.start();
        }
        ready.await();
        System.out.println("READY");
        // The adb shell session supplies a single newline to stop both sockets.
        System.in.read();
    }
}
