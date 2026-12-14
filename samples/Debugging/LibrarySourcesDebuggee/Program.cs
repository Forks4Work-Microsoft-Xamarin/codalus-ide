// Library frames while debugging (M68a): each library's source is gone after the build. EmbeddedLib's PDB embeds it,
// LinkedLib's PDB points at it through Source Link (the test serves it on loopback), and PlainLib has no PDB at all,
// so the debugger shows it decompiled.
var total = EmbeddedLib.Embedded.Add(2, 3); // [embedded]
total += LinkedLib.Linked.Twice(total); // [linked]
total += PlainLib.Plain.Square(total); // [plain]
Console.WriteLine(total); // [end]
return 0;
