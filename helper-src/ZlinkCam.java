/**
 * Starts scrcpy's server with a very short command line. Some Samsung firmwares abort the video encoder
 * ("stack corruption detected") when the process command line is long, so the options arrive in ZL_ARGS.
 *
 * Build: javac --release 8 ZlinkCam.java && dx --dex --output=../helper/zlink-launcher.jar ZlinkCam.class
 */
public class ZlinkCam {
    public static void main(String[] ignored) throws Exception {
        String[] args = System.getenv("ZL_ARGS").split(" ");
        Class.forName("com.genymobile.scrcpy.Server").getMethod("main", String[].class).invoke(null, (Object) args);
    }
}
