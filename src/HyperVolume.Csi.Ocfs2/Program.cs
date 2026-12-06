using HyperVolume.Csi.Devices;

// Publish spike (plan 07, first implementation step): touches a public type of the referenced HyperVolume.Csi
// executable, so Native AOT has to compile it in. Replaced by the real entry point in a later step.
var exec = new ProcessExec([]);
Console.WriteLine($"hypervolume-ocfs2: publish spike ({exec.GetType().FullName})");
return 0;
