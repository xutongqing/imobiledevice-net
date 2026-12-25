// The endpoint and tunnel assertion have to live on the same XPC connection.
#import <Foundation/Foundation.h>
#import <xpc/xpc.h>

static xpc_object_t field(xpc_object_t x, const char *key) {
    return x && xpc_get_type(x) == XPC_TYPE_DICTIONARY ? xpc_dictionary_get_value(x, key) : nil;
}
static xpc_object_t message(const char *name, xpc_object_t value) {
    xpc_object_t request = xpc_dictionary_create(NULL, NULL, 0);
    xpc_dictionary_set_string(request, "mangledTypeName", name);
    xpc_dictionary_set_value(request, "value", value);
    return request;
}
static void printJSON(id value) {
    NSData *data = [NSJSONSerialization dataWithJSONObject:value options:0 error:NULL];
    fwrite(data.bytes, 1, data.length, stdout);
    puts("");
    fflush(stdout);
}
int main(int argc, char **argv) {
    @autoreleasepool {
        if (argc < 2) return 2;
        dispatch_queue_t events = dispatch_queue_create("imobiledevice.pairing", DISPATCH_QUEUE_SERIAL);
        NSMutableDictionary *found = [NSMutableDictionary dictionary], *endpoints = [NSMutableDictionary dictionary];
        xpc_connection_t service = xpc_connection_create_mach_service("com.apple.CoreDevice.remotepairingd", events, 0);
        xpc_connection_set_event_handler(service, ^(xpc_object_t event) {
            xpc_object_t info = field(field(field(field(event, "value"), "deviceFound"), "_0"), "deviceInfo");
            if (!info) return;
            const char *uid = xpc_dictionary_get_string(info, "udid");
            if (!uid) return;
            NSString *key = @(uid);
            NSMutableDictionary *item = [@{@"udid":key} mutableCopy];
            for (NSString *name in @[@"name", @"model", @"osVersion", @"identifier"]) {
                const char *value = xpc_dictionary_get_string(info, name.UTF8String);
                if (value) item[name] = @(value);
            }
            size_t length = 0;
            const void *data = xpc_dictionary_get_data(info, "deviceKVSData", &length);
            if (data && length <= 8*1024*1024)
                item[@"kvs"] = [[NSData dataWithBytes:data length:length] base64EncodedStringWithOptions:0];
            found[key] = item;
            xpc_object_t endpoint = field(info,"endpoint");
            if (endpoint && xpc_get_type(endpoint) == XPC_TYPE_ENDPOINT) endpoints[key] = endpoint;
        });
        xpc_connection_activate(service);
        xpc_object_t browse = xpc_dictionary_create(NULL,NULL,0);
        xpc_dictionary_set_bool(browse,"currentDevicesOnly",false);
        xpc_connection_send_message_with_reply(service, message("RemotePairing.BrowseRequest",browse), events, ^(xpc_object_t reply){});
        [NSThread sleepForTimeInterval:atof(argv[1])];
        dispatch_sync(events, ^{ printJSON(found.allValues); });
        if (argc == 2) return 0;
        char selected[256];
        if (!fgets(selected, sizeof(selected), stdin)) return 0;
        selected[strcspn(selected,"\r\n")] = 0;
        __block xpc_endpoint_t endpoint;
        NSString *key = @(selected); dispatch_sync(events, ^{ endpoint = endpoints[key]; });
        if (!endpoint) return 3;
        xpc_connection_t device = xpc_connection_create_from_endpoint(endpoint);
        xpc_connection_set_event_handler(device, ^(xpc_object_t event){});
        xpc_connection_activate(device);
        xpc_object_t pair = xpc_dictionary_create(NULL,NULL,0);
        xpc_dictionary_set_bool(pair, "requireNonInteractive", true);
        xpc_object_t result = xpc_connection_send_message_with_reply_sync(device, message("RemotePairing.InitiatePairingCommand", pair));
        xpc_object_t error = field(result, "error");
        if (error && xpc_dictionary_get_int64(error, "code") != 1002) return 4;
        xpc_object_t create = xpc_dictionary_create(NULL,NULL,0);
        xpc_dictionary_set_int64(create,"flags",0);
        xpc_object_t reply = xpc_connection_send_message_with_reply_sync(device, message("RemotePairing.CreateAssertionCommand", create));
        xpc_object_t response = field(reply,"response"), info = field(response,"info"), assertion = field(response,"assertionIdentifier");
        const char *address = info ? xpc_dictionary_get_string(info,"tunnelIPAddress") : NULL;
        if (address && assertion) {
            printJSON(@{@"address":@(address)});
            getchar();
        }
        if (assertion) {
            xpc_object_t release = xpc_dictionary_create(NULL,NULL,0);
            xpc_dictionary_set_value(release,"assertionIdentifier",assertion);
            (void)xpc_connection_send_message_with_reply_sync(device, message("RemotePairing.ReleaseAssertionRequest",release));
        }
        return address ? 0 : 5;
    }
}
