// Godot's Error enum and its names, from core/error/error_list.h and error_list.cpp, tag 4.8-stable.
// Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

namespace Codalus.GDScript;

/// <summary>Godot's <c>Error</c>.</summary>
public enum GodotError
{
    Ok,
    Failed,
    Unavailable,
    Unconfigured,
    Unauthorized,
    ParameterRangeError,
    OutOfMemory,
    FileNotFound,
    FileBadDrive,
    FileBadPath,
    FileNoPermission,
    FileAlreadyInUse,
    FileCantOpen,
    FileCantWrite,
    FileCantRead,
    FileUnrecognized,
    FileCorrupt,
    FileMissingDependencies,
    FileEof,
    CantOpen,
    CantCreate,
    QueryFailed,
    AlreadyInUse,
    Locked,
    Timeout,
    CantConnect,
    CantResolve,
    ConnectionError,
    CantAcquireResource,
    CantFork,
    InvalidData,
    InvalidParameter,
    AlreadyExists,
    DoesNotExist,
    DatabaseCantRead,
    DatabaseCantWrite,
    CompilationFailed,
    MethodNotFound,
    LinkFailed,
    ScriptFailed,
    CyclicLink,
    InvalidDeclaration,
    DuplicateSymbol,
    ParseError,
    Busy,
    Skip,
    Help,
    Bug,
    PrinterOnFire,
}

/// <summary>Godot's <c>error_names</c>.</summary>
public static class GodotErrors
{
    private static readonly string[] s_names =
    [
        "OK", "Failed", "Unavailable", "Unconfigured", "Unauthorized", "Parameter out of range", "Out of memory",
        "File not found", "File: Bad drive", "File: Bad path", "File: Permission denied", "File already in use",
        "Can't open file", "Can't write file", "Can't read file", "File unrecognized", "File corrupt",
        "Missing dependencies for file", "End of file", "Can't open", "Can't create", "Query failed", "Already in use",
        "Locked", "Timeout", "Can't connect", "Can't resolve", "Connection error", "Can't acquire resource", "Can't fork",
        "Invalid data", "Invalid parameter", "Already exists", "Does not exist", "Can't read database",
        "Can't write database", "Compilation failed", "Method not found", "Link failed", "Script failed",
        "Cyclic link detected", "Invalid declaration", "Duplicate symbol", "Parse error", "Busy", "Skip", "Help", "Bug",
        "Printer on fire",
    ];

    /// <summary>The error's name as Godot prints it.</summary>
    public static string GetName(GodotError error) => (int)error >= 0 && (int)error < s_names.Length ? s_names[(int)error] : "";
}
