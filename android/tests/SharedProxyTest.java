import com.nexs.link.SharedProxy;
import java.net.InetAddress;

public class SharedProxyTest {
    public static void main(String[] args) throws Exception {
        String[] local = {"127.0.0.1", "0.0.0.0", "10.1.2.3", "192.168.43.1", "172.16.0.1", "169.254.1.1", "100.64.0.1", "::1", "fe80::1", "fd00::1", "224.0.0.1"};
        String[] open = {"1.1.1.1", "142.250.1.1", "100.128.0.1", "2606:4700::1111"};
        for (String a : local) if (SharedProxy.isPublic(InetAddress.getByName(a))) throw new AssertionError("allowed " + a);
        for (String a : open) if (!SharedProxy.isPublic(InetAddress.getByName(a))) throw new AssertionError("blocked " + a);
        System.out.println("SharedProxyTest ok");
    }
}
