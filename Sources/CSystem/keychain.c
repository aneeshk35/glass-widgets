#include "csystem.h"
#include <Security/Security.h>

// The only switch that works for the login keychain, and there's no replacement for it.
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
void keychain_allow_dialogs(int allowed) { SecKeychainSetUserInteractionAllowed(allowed != 0); }
#pragma clang diagnostic pop
