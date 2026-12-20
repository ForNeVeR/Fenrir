// SPDX-FileCopyrightText: 2020-2026 Fenrir contributors <https://github.com/ForNeVeR/Fenrir>
//
// SPDX-License-Identifier: MIT

/// Functions to manipulate Git commits.
module Fenrir.Git.Commits

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open FSharp.Control
open Fenrir.Git.Metadata
open Fenrir.Git.Packing
open Fenrir.Git.Zlib
open JetBrains.Lifetimes
open TruePath

let private GetHeadlessCommitBody(decodedInput: Stream): CommitBody =
    let enc = Encoding.UTF8
    use sr = new StreamReader(decodedInput, enc)
    let tree = nonNull(sr.ReadLine()).Substring(5) |> Sha1Hash.OfHexString
    let rec parseParents (s : StreamReader) (P : Sha1Hash list) : Sha1Hash list * string[] =
        let str = nonNull <| s.ReadLine()
        match str.Substring(0, 7) with
            | "parent " -> parseParents s (List.append P [Sha1Hash.OfHexString <| str.Substring(7, 40)])
            | _         -> (P, [|str|])
    let p, r = parseParents sr []
    let rr = sr.ReadToEnd().Split "\n" |> Array.append r
    { Tree = tree; Parents = (Array.ofList p); Rest = rr }

/// Reads the commit body from a stream.
let ReadCommitBody(decodedInput: Stream): CommitBody =
    match (Objects.ReadHeaderFromStream decodedInput).Type with
        | GitObjectType.GitTree   -> failwithf "Found tree file instead of commit file"
        | GitObjectType.GitBlob   -> failwithf "Found blob file instead of commit file"
        | GitObjectType.GitCommit -> GetHeadlessCommitBody decodedInput
        | x -> failwithf $"Unknown Git object type: {x}."

/// Writes the commit body's internal representation as a Git object to a passed stream.
let WriteCommitBody(commit: CommitBody, stream: Stream): unit =
    let printParent(hash: Sha1Hash): unit =
        stream.Write(ReadOnlySpan<byte>("parent "B))
        stream.Write((hash.ToString() |> Encoding.UTF8.GetBytes).AsSpan())
        stream.WriteByte('\n'B)

    stream.Write(ReadOnlySpan<byte>("tree "B))
    stream.Write(ReadOnlySpan<byte>(commit.Tree.ToString() |> Encoding.ASCII.GetBytes))
    stream.WriteByte('\n'B)

    Array.iter printParent commit.Parents
    stream.Write(ReadOnlySpan<byte>(String.Join('\n', commit.Rest) |> Encoding.ASCII.GetBytes))

/// <summary>Reads a commit with specified <paramref name="hash"/>.</summary>
/// <param name="index">Pack file index of the repository.</param>
/// <param name="gitDirectory">Path to the <c>.git</c> directory.</param>
/// <param name="hash">Commit hash.</param>
let ReadCommit(index: PackIndex, gitDirectory: LocalPath, hash: Sha1Hash): Task<Commit> = task {
    let pathToFile = Objects.GetRawObjectPath(gitDirectory, hash)
    let! body = task {
        match File.Exists pathToFile.Value with
        | true ->
            use input = new FileStream(pathToFile.Value, FileMode.Open, FileAccess.Read, FileShare.Read)
            use decodedInput = input |> getDecodedStream
            return decodedInput |> ReadCommitBody
        | false ->
            let! packedObject = ReadPackedObject(index, hash)
            match packedObject with
            | null -> return raise(FileNotFoundException($"Git commit {hash} was not found."))
            | obj ->
                use po = obj
                return po.Stream |> GetHeadlessCommitBody
    }
    return { Hash = hash; Body = body }
}

/// Maximum amount of commit bodies to be held in memory while looking ahead in the history.
[<Literal>]
let private MaxHeldCommitBodies = 1024

/// Extracts the Unix timestamp from the committer line. Returns zero if the line is absent or malformed.
let private GetCommitterDate(body: CommitBody): int64 =
    let committer =
        body.Rest
        |> Seq.takeWhile(fun line -> line <> "")
        |> Seq.tryFind _.StartsWith("committer ", StringComparison.Ordinal)
    match committer with
    | None -> 0L
    | Some line ->
        let date = line.Substring(line.LastIndexOf '>' + 1).Split(' ', StringSplitOptions.RemoveEmptyEntries)
        match date |> Array.tryHead |> Option.map Int64.TryParse with
        | Some(true, timestamp) -> timestamp
        | _ -> 0L

/// <summary>A commit that was already read but not yet returned from the traversal.</summary>
/// <param name="hash">Commit hash.</param>
/// <param name="body">Commit body.</param>
/// <param name="retainBody">Whether to hold the commit body in memory.</param>
/// <param name="isShallow">Whether this is a shallow boundary with no parents visible to traversal.</param>
type internal TraversalNode(hash: Sha1Hash, body: CommitBody, retainBody: bool, isShallow: bool) =
    member val Hash = hash
    /// A commit may list the same parent several times, but should be counted as its child only once.
    member val Parents = if isShallow then [||] else Array.distinct body.Parents
    /// Priority for queues that should process the newest commits first.
    member val Priority = -(GetCommitterDate body)
    member val UnreturnedChildren = 0 with get, set
    /// Empty if there were too many bodies in memory already. Such commits are read again when returned.
    member val HeldBody = if retainBody then ValueSome body else ValueNone

/// The part of the history that was already read but not yet returned from the traversal.
type internal TraversalWindow(index: PackIndex, gitDirectory: LocalPath) =
    let nodes = Dictionary<Sha1Hash, TraversalNode>()
    // Git treats shallow boundaries as roots without changing the stored commit objects.
    let shallowCommits =
        try
            File.ReadLines((gitDirectory / "shallow").Value)
            |> Seq.map Sha1Hash.OfHexString
            |> HashSet<Sha1Hash>
        with :? FileNotFoundException -> HashSet<Sha1Hash>()
    let mutable heldBodyCount = 0

    /// Whether all the commits read so far have been returned.
    member _.IsEmpty: bool = nodes.Count = 0

    /// Reads a commit and adds it to the window.
    member _.Add(hash: Sha1Hash): Task<TraversalNode> = task {
        let! commit = ReadCommit(index, gitDirectory, hash)
        let retainBody = heldBodyCount < MaxHeldCommitBodies
        let node = TraversalNode(hash, commit.Body, retainBody, shallowCommits.Contains hash)
        if retainBody then heldBodyCount <- heldBodyCount + 1
        nodes.Add(hash, node)
        return node
    }

    /// Removes a node from the window and returns the corresponding commit.
    member _.Take(node: TraversalNode): Task<Commit> = task {
        nodes.Remove node.Hash |> ignore
        match node.HeldBody with
        | ValueSome body ->
            heldBodyCount <- heldBodyCount - 1
            return { Hash = node.Hash; Body = body }
        | ValueNone -> return! ReadCommit(index, gitDirectory, node.Hash)
    }

    /// <summary>
    ///     <para>
    ///         Reads the ancestors of the <paramref name="start"/> node until the amount of children is known for each
    ///         commit in the window. Should only be called when the window is empty.
    ///     </para>
    ///     <para>
    ///         This happens when all the history is read, or when all the branches converge: there's only one commit
    ///         left whose parents weren't visited. If no root commit was visited, then any other commit in the window
    ///         has a path to that one, and thus cannot be its ancestor: the rest of the history contains no children of
    ///         the commits in the window. If a root commit was visited, then there might be no such path, so the whole
    ///         history has to be read.
    ///     </para>
    ///     <para>
    ///         Newer commits are visited first, for the branches to converge as early as possible. The commit dates are
    ///         not reliable, but they only affect the amount of commits to read, and not the correctness.
    ///     </para>
    /// </summary>
    /// <param name="start">The last commit returned from the window.</param>
    /// <param name="cancellationToken">Token to interrupt the reading: there might be a lot of commits to read.</param>
    member this.LookAhead(start: TraversalNode, cancellationToken: CancellationToken): Task<unit> = task {
        let frontier = PriorityQueue<TraversalNode, int64>()
        let mutable node = start
        let mutable isRootVisited = false
        let mutable isFinished = false
        while not isFinished do
            if node.Parents.Length = 0 then isRootVisited <- true
            for parentHash in node.Parents do
                let mutable parent = Unchecked.defaultof<_>
                if not <| nodes.TryGetValue(parentHash, &parent) then
                    cancellationToken.ThrowIfCancellationRequested()
                    let! newNode = this.Add parentHash
                    frontier.Enqueue(newNode, newNode.Priority)
                    parent <- newNode
                parent.UnreturnedChildren <- parent.UnreturnedChildren + 1

            let isConverged = frontier.Count = 1 && not isRootVisited
            if frontier.Count = 0 || isConverged then
                isFinished <- true
            else
                node <- frontier.Dequeue()
    }

    /// Marks the node as returned. Returns its parents that have no more unreturned children.
    member _.ReleaseParents(node: TraversalNode): TraversalNode[] = [|
        for parentHash in node.Parents do
            let parent = nodes[parentHash]
            parent.UnreturnedChildren <- parent.UnreturnedChildren - 1
            if parent.UnreturnedChildren = 0 then parent
    |]

/// <summary>
/// Starting with commit <paramref name="headCommitHash"/>, will enumerate all its parents. The enumeration order
/// between commits not related via parent-child relationship is unspecified, but any commit is guaranteed to be
/// returned <i>before</i> any of its parents.
/// </summary>
/// <remarks>
/// The history is read lazily. To guarantee the order, after a merge commit, the merged branches are read ahead up to
/// the point where they converge. Shallow boundary commits are treated as roots without changing their bodies.
/// Only the commits that were read but not yet returned are tracked in memory. In the
/// worst case (e.g., if there are always some unmerged parallel branches, or if unrelated histories were merged), this
/// might be the whole history, but the amount of full commit bodies held in memory is always limited.
/// </remarks>
/// <param name="gitDirectory">Path to the <c>.git</c> directory.</param>
/// <param name="headCommitHash">Hash of the starting commit.</param>
let TraverseCommits(gitDirectory: LocalPath, headCommitHash: Sha1Hash): IAsyncEnumerable<Commit> =
    asyncSeq {
        use ld = new LifetimeDefinition()
        let index = PackIndex(ld.Lifetime, gitDirectory)
        let window = TraversalWindow(index, gitDirectory)
        // Commits that have all their children already returned:
        let readyNodes = PriorityQueue<TraversalNode, int64>()

        let! head = Async.AwaitTask <| window.Add headCommitHash
        readyNodes.Enqueue(head, head.Priority)
        while readyNodes.Count > 0 do
            let node = readyNodes.Dequeue()
            let! commit = Async.AwaitTask <| window.Take node
            yield commit

            // The commit on which the branches have converged is always the last one to be returned from the window.
            if window.IsEmpty then
                let! cancellationToken = Async.CancellationToken
                do! Async.AwaitTask <| window.LookAhead(node, cancellationToken)
            for parent in window.ReleaseParents node do
                readyNodes.Enqueue(parent, parent.Priority)
    }
