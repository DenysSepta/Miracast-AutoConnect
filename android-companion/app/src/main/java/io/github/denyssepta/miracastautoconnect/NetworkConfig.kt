package io.github.denyssepta.miracastautoconnect

object NetworkConfig {
    const val UDP_TRIGGER_PORT = 8888
    const val PREF_TRIGGER_SECRET = "trigger_secret"
    const val CONFIG_ACTION = "io.github.denyssepta.miracastautoconnect.CONFIGURE_V2"
    const val CAPTURE_KEY_ACTION = "io.github.denyssepta.miracastautoconnect.CAPTURE_KEY"
    const val PREF_CAPTURE_KEY_LOGGING = "capture_key_logging"
    const val PREF_CAPTURE_KEY_LOGGING_UNTIL = "capture_key_logging_until"
    const val PREFS_NAME = "miracast_autoconnect"
    const val PREF_RECEIVER_PACKAGE = "receiver_package"
    const val PREF_PC_IP = "pc_ip"
    const val PREF_UDP_PORT = "udp_port"
    const val PREF_TRIGGER_KEYS = "trigger_key_codes"
    const val DEFAULT_TRIGGER_KEYS = "193,194"
}
