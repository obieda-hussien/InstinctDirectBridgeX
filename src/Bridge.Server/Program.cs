using Bridge.Mcp;

// The Windows host: mounts the shared bridge host and injects the Windows-only desktop engine.
// Phase 3 adds the desktop engine registration here.
var result = BridgeHost.Build(args);
await result.App.RunAsync();
