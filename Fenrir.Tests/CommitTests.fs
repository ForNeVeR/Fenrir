// SPDX-FileCopyrightText: 2020-2026 Fenrir contributors <https://github.com/ForNeVeR/Fenrir>
//
// SPDX-License-Identifier: MIT

module Fenrir.Tests.CommitTests

open System
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open FSharp.Control
open Fenrir.Git
open Fenrir.Git.Metadata
open Fenrir.Tests.TestUtils
open JetBrains.Lifetimes
open TruePath
open Xunit

[<Fact>]
let ``The program should parse commits properly``(): Task = task {
    use ld = new LifetimeDefinition()
    let index = PackIndex(ld.Lifetime, TestDataRoot)
    let! cmt = Commits.ReadCommit(index, TestDataRoot, "3cb4a57f644f322c852201a68d2211026912a228" |> Sha1Hash.OfHexString)
    Assert.Equal(cmt.Hash, "3cb4a57f644f322c852201a68d2211026912a228" |> Sha1Hash.OfHexString)
    Assert.Equal(cmt.Body.Tree, "25e78c44e06b1e5c9c9e39a6a827734eee784066" |> Sha1Hash.OfHexString)
    Assert.Equal(cmt.Body.Parents[1], "62f4d4ce40041cd6295eb4a3d663724b4952e7b5" |> Sha1Hash.OfHexString)
    Assert.Equal(cmt.Body.Parents[0], "c0573616ea63dba6c4b13398058b0950c33a524c" |> Sha1Hash.OfHexString)
}

[<Fact>]
let ``Program should change and find hash of parent tree in commit properly``(): Task = task {
    use ld = new LifetimeDefinition()
    let index = PackIndex(ld.Lifetime, TestDataRoot)
    let! cmt = Commits.ReadCommit(index, TestDataRoot, "3cb4a57f644f322c852201a68d2211026912a228" |> Sha1Hash.OfHexString)
    let newHash = "0000000000000000000000000000000000000000" |> Sha1Hash.OfHexString
    let newCmt = { cmt.Body with Tree = newHash }
    Assert.Equal(newCmt.Tree, newHash)
}

[<Fact>]
let ``Printing of parsed commit should not change the content``(): Task = task {
    use ld = new LifetimeDefinition()
    let index = PackIndex(ld.Lifetime, TestDataRoot)
    let! cmt = Commits.ReadCommit(index, TestDataRoot, "3cb4a57f644f322c852201a68d2211026912a228" |> Sha1Hash.OfHexString)
    use outputPrinted = Tools.doAndRewind(fun out -> Commits.WriteCommitBody(cmt.Body, out))

    let objectFilePath = TestDataRoot / "objects" / "3c" / "b4a57f644f322c852201a68d2211026912a228"
    use input = new FileStream(objectFilePath.Value, FileMode.Open, FileAccess.Read, FileShare.Read)
    use tempStream = Tools.doAndRewind(fun out -> Zlib.UnpackObject(input, out))
    use outputActual = new MemoryStream()
    Objects.Guillotine(tempStream, outputActual) |> ignore
    outputActual.Position <- 0L

    Assert.Equal<byte>(outputPrinted.ToArray(), outputActual.ToArray())
}

let private CreateCommit(message: string, date: int64, parents: Commit seq): Commit * MemoryStream =
    let signature = $"Test User <test@example.com> {date} +0000"
    let body = {
        Tree = "4b825dc642cb6eb9a060e54bf8d69288fbee4904" |> Sha1Hash.OfHexString
        Parents = parents |> Seq.map _.Hash |> Seq.toArray
        Rest = [| $"author {signature}"; $"committer {signature}"; ""; message; "" |]
    }
    use input = Tools.doAndRewind(fun out -> Commits.WriteCommitBody(body, out))
    let object = new MemoryStream()
    let hash = Objects.WriteObject(GitObjectType.GitCommit, input, object)
    { Hash = hash; Body = body }, object

let private WriteCommit (gitDir: LocalPath) (message: string) (date: int64) (parents: Commit seq): Commit =
    let commit, object = CreateCommit(message, date, parents)
    use object = object
    Objects.WriteToFile(gitDir, object, commit.Hash)
    commit

let private GetMessage(commit: Commit): string = commit.Body.Rest[3]

let private Traverse(gitDir: LocalPath, head: Commit): Task<Commit[]> =
    Commits.TraverseCommits(gitDir, head.Hash) |> AsyncSeq.toArrayAsync |> Async.StartAsTask

/// Verifies that every expected commit is returned exactly once, and before any of its parents.
let private AssertTraversal(gitDir: LocalPath, head: Commit, expected: Commit seq): Task = task {
    let! actual = Traverse(gitDir, head)

    let sortedMessages = Seq.map GetMessage >> Seq.sort >> Seq.toArray
    Assert.Equal<string>(sortedMessages expected, sortedMessages actual)

    let expectedBodies = expected |> Seq.map(fun c -> KeyValuePair(c.Hash, c.Body)) |> Dictionary
    let positions = actual |> Seq.mapi(fun i c -> KeyValuePair(c.Hash, i)) |> Dictionary
    for commit in actual do
        Assert.Equal(expectedBodies[commit.Hash], commit.Body)
        for parent in commit.Body.Parents do
            Assert.True(
                positions[commit.Hash] < positions[parent],
                $"Commit \"{GetMessage commit}\" should be returned before its parent {parent}."
            )
}

[<Fact>]
let ``TraverseCommits should return a merge base after both of the merged branches``(): Task =
    DoInTempDirectoryAsync(fun gitDir -> task {
        let commit = WriteCommit gitDir
        let x = commit "X" 1L []
        let p2 = commit "P2" 2L [x]
        let p1 = commit "P1" 3L [x]
        let m = commit "M" 4L [p1; p2]

        do! AssertTraversal(gitDir, m, [m; p1; p2; x])
    })

[<Theory>]
[<InlineData(1)>]
[<InlineData(2)>]
let ``TraverseCommits should stop at declared shallow boundaries without changing commit bodies``(depth: int): Task =
    DoInTempDirectoryAsync(fun gitDir -> task {
        let commit = WriteCommit gitDir
        let root = commit "Root" 1L []
        let left = commit "Left" 3L [root]
        let right = commit "Right" 2L [root]
        let head = commit "Merge" 4L [left; right]
        let boundaries, omitted, expected =
            if depth = 1 then [head], [left; right; root], [|head|]
            else [left; right], [root], [|head; left; right|]

        File.WriteAllLines((gitDir / "shallow").Value, boundaries |> Seq.map(fun c -> string c.Hash))
        for item in omitted do
            File.Delete((Objects.GetRawObjectPath(gitDir, item.Hash)).Value)

        let! actual = Traverse(gitDir, head)
        Assert.Equal(head.Hash, actual[0].Hash)
        let sortedHashes (items: Commit seq) = items |> Seq.map (fun c -> string c.Hash) |> Seq.sort
        Assert.Equal<string>(sortedHashes expected, sortedHashes actual)
        for item in actual do
            let original = expected |> Array.find(fun c -> c.Hash = item.Hash)
            Assert.Equal(original.Body, item.Body)

        use ld = new LifetimeDefinition()
        let index = PackIndex(ld.Lifetime, gitDir)
        for boundary in boundaries do
            let! stored = Commits.ReadCommit(index, gitDir, boundary.Hash)
            Assert.Equal(boundary.Body, stored.Body)

        let! error = Assert.ThrowsAsync<FileNotFoundException>(fun() -> Commits.ReadCommit(index, gitDir, root.Hash) :> Task)
        Assert.Contains(string root.Hash, error.Message)
    })

[<Fact>]
let ``TraverseCommits should preserve the order if the commit dates are skewed``(): Task =
    DoInTempDirectoryAsync(fun gitDir -> task {
        let commit = WriteCommit gitDir
        let z = commit "Z" 600L []
        let y = commit "Y" 500L [z]
        let x = commit "X" 400L [y]
        let p1 = commit "P1" 1L [x]
        let q = commit "Q" 300L [x]
        let p2 = commit "P2" 100L [q]
        let m = commit "M" 50L [p1; p2]

        do! AssertTraversal(gitDir, m, [m; p1; p2; q; x; y; z])
    })

[<Fact>]
let ``TraverseCommits should support a root commit being an ancestor of another branch``(): Task =
    DoInTempDirectoryAsync(fun gitDir -> task {
        let commit = WriteCommit gitDir
        let root = commit "Root" 1000L []
        let b = commit "B" 40L [root]
        let a = commit "A" 50L [b]
        let m = commit "M" 60L [root; a]

        do! AssertTraversal(gitDir, m, [m; a; b; root])
    })

[<Fact>]
let ``TraverseCommits should support several root commits``(): Task =
    DoInTempDirectoryAsync(fun gitDir -> task {
        let commit = WriteCommit gitDir
        let root1 = commit "Root1" 1L []
        let a1 = commit "A1" 2L [root1]
        let root2 = commit "Root2" 10L []
        let b1 = commit "B1" 11L [root2]
        let a2 = commit "A2" 12L [a1]
        let m1 = commit "M1" 13L [a2; b1]
        let a3 = commit "A3" 14L [m1]

        do! AssertTraversal(gitDir, a3, [a3; m1; a2; b1; root2; a1; root1])
    })

[<Fact>]
let ``TraverseCommits should support criss-cross and octopus merges``(): Task =
    DoInTempDirectoryAsync(fun gitDir -> task {
        let commit = WriteCommit gitDir
        let root = commit "Root" 1L []
        let a1 = commit "A1" 2L [root]
        let b1 = commit "B1" 3L [root]
        let a2 = commit "A2" 4L [a1; b1]
        let b2 = commit "B2" 5L [b1; a1]
        let c = commit "C" 6L [a1]
        let octopus = commit "Octopus" 7L [a2; b2; c; a2]
        let head = commit "Head" 8L [octopus]

        do! AssertTraversal(gitDir, head, [head; octopus; a2; b2; c; a1; b1; root])
    })

[<Fact>]
let ``TraverseCommits should support long parallel branches``(): Task =
    DoInTempDirectoryAsync(fun gitDir -> task {
        let root = WriteCommit gitDir "Root" 0L []
        let fork = WriteCommit gitDir "Fork" 1L [root]
        let all = List [root; fork]
        let createBranch name length =
            let mutable tip = fork
            for i in 1 .. length do
                tip <- WriteCommit gitDir $"{name}{i}" (int64 i + 1L) [tip]
                all.Add tip
            tip

        // Together, these should be longer than the amount of commit bodies held in memory by the traversal.
        let a = createBranch "A" 700
        let b = createBranch "B" 700
        let m = WriteCommit gitDir "M" 1000L [a; b]
        all.Add m

        do! AssertTraversal(gitDir, m, all)
    })

[<Fact>]
let ``TraverseCommits should not read the history past a merge base ahead of time``(): Task =
    DoInTempDirectoryAsync(fun gitDir -> task {
        let missing, object = CreateCommit("Missing", 1L, [])
        object.Dispose()

        let commit = WriteCommit gitDir
        let x = commit "X" 2L [missing]
        let p2 = commit "P2" 3L [x]
        let p1 = commit "P1" 4L [x]
        let m = commit "M" 5L [p1; p2]

        let! commits =
            Commits.TraverseCommits(gitDir, m.Hash)
            |> AsyncSeq.take 4
            |> AsyncSeq.toArrayAsync
        Assert.Equal<string>([| "M"; "P1"; "P2"; "X" |], commits |> Array.map GetMessage)
    })

[<Fact>]
let ``Looking ahead in the history should be cancellable``(): Task =
    DoInTempDirectoryAsync(fun gitDir -> task {
        let commit = WriteCommit gitDir
        let x = commit "X" 1L []
        let p2 = commit "P2" 2L [x]
        let p1 = commit "P1" 3L [x]
        let m = commit "M" 4L [p1; p2]

        use ld = new LifetimeDefinition()
        let window = Commits.TraversalWindow(PackIndex(ld.Lifetime, gitDir), gitDir)
        let! head = window.Add m.Hash
        let! _ = window.Take head

        use cts = new CancellationTokenSource()
        cts.Cancel()
        let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(fun() -> window.LookAhead(head, cts.Token))
        ()
    })
