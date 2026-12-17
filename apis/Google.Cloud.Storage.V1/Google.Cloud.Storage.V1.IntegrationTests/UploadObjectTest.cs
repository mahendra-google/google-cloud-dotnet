// Copyright 2015 Google Inc. All Rights Reserved.
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using Google.Apis.Http;
using Google.Apis.Storage.v1.Data;
using Google.Apis.Upload;
using Google.Cloud.ClientTesting;
using Grpc.Core.Interceptors;
using System;
using System.Collections.Generic;
using System.Configuration;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Google.Cloud.Storage.V1.IntegrationTests.TestHelpers;
using Object = Google.Apis.Storage.v1.Data.Object;

namespace Google.Cloud.Storage.V1.IntegrationTests
{

    [Collection(nameof(StorageFixture))]
    public class UploadObjectTest
    {
        private readonly StorageFixture _fixture;

        public UploadObjectTest(StorageFixture fixture)
        {
            _fixture = fixture;
        }

        [Fact]
        public void SimpleUpload()
        {
            var name = IdGenerator.FromGuid();
            var contentType = "application/octet-stream";
            var source = GenerateData(100);
            var result = _fixture.Client.UploadObject(_fixture.MultiVersionBucket, name, contentType, source);
            Assert.Equal(_fixture.MultiVersionBucket, result.Bucket);
            Assert.Equal(name, result.Name);
            Assert.Equal(contentType, result.ContentType);
            ValidateData(_fixture.MultiVersionBucket, name, source);
        }

        [Fact]
        public void CorsUpload()
        {
            var name = IdGenerator.FromGuid();
            var contentType = "application/octet-stream";
            var source = GenerateData(100);
            var options = new UploadObjectOptions { Origin = "http://nodatime.org" };
            var result = _fixture.Client.UploadObject(_fixture.MultiVersionBucket, name, contentType, source, options);
            Assert.Equal(_fixture.MultiVersionBucket, result.Bucket);
            Assert.Equal(name, result.Name);
            Assert.Equal(contentType, result.ContentType);
            ValidateData(_fixture.MultiVersionBucket, name, source);
        }

        [Fact]
        public void UploadWithObject()
        {
            var destination = new Object
            {
                Bucket = _fixture.MultiVersionBucket,
                Name = IdGenerator.FromGuid(),
                ContentType = "test/type",
                ContentDisposition = "attachment",
                Metadata = new Dictionary<string, string> { { "x", "y" } }
            };
            var source = GenerateData(100);
            var result = _fixture.Client.UploadObject(destination, source);
            Assert.NotSame(destination, result);
            Assert.Equal(destination.Name, result.Name);
            Assert.Equal(destination.Bucket, result.Bucket);
            Assert.Equal(destination.ContentType, result.ContentType);
            Assert.Equal(destination.ContentDisposition, result.ContentDisposition);
            Assert.Equal(destination.Metadata, result.Metadata);
            ValidateData(_fixture.MultiVersionBucket, destination.Name, source);
        }

        [Fact]
        public void UploadObjectWithObjectContexts()
        {
            string contextKey = $"A\u00F1\u03A9\U0001F680-{IdGenerator.FromGuid()}";
            string contextValue = $"Ab\u00F1\u03A9\U0001F680-{IdGenerator.FromGuid()}";
            var custom = new Dictionary<string, ObjectCustomContextPayload>
            {
                { contextKey, new ObjectCustomContextPayload { Value = contextValue } }
            };
            var destination = new Object
            {
                Bucket = _fixture.MultiVersionBucket,
                Name = IdGenerator.FromGuid(),
                Contexts = new Object.ContextsData { Custom = custom }
            };
            var source = GenerateData(100);
            var result = _fixture.Client.UploadObject(destination, source);
            Assert.Equal(destination.Name, result.Name);
            Assert.Equal(destination.Bucket, result.Bucket);
            var resultEntry = Assert.Single(result.Contexts.Custom);
            Assert.Equal(contextKey, resultEntry.Key);
            Assert.Equal(contextValue, resultEntry.Value.Value);
            Assert.NotNull(resultEntry.Value.CreateTimeRaw);
            Assert.NotNull(resultEntry.Value.UpdateTimeRaw);
            ValidateData(_fixture.MultiVersionBucket, destination.Name, source);
        }

        [Fact]
        public async Task UploadAsyncWithProgress()
        {
            var chunks = 2;
            var name = IdGenerator.FromGuid();
            var contentType = "application/octet-stream";
            var source = GenerateData(UploadObjectOptions.MinimumChunkSize * chunks);
            IList<IUploadProgress> progresses = new List<IUploadProgress>();
            var progress = new Progress<IUploadProgress>(p => progresses.Add(p));
            var result = await _fixture.Client.UploadObjectAsync(_fixture.MultiVersionBucket, name, contentType, source,
                new UploadObjectOptions { ChunkSize = UploadObjectOptions.MinimumChunkSize },
                CancellationToken.None, progress);

            Assert.Collection(progresses,
                first => CheckProgress(first, UploadStatus.Starting),
                second => CheckProgress(second, UploadStatus.Uploading),
                third => CheckProgress(third, UploadStatus.Completed));
            Assert.Equal(name, result.Name); // Assume the rest of the properties are okay...
            ValidateData(_fixture.MultiVersionBucket, name, source);

            void CheckProgress(IUploadProgress progress, UploadStatus expectedStatus)
            {
                progress.ThrowOnFailure();
                Assert.Equal(expectedStatus, progress.Status);
            }
        }

        [Fact]
        public void ReplaceObject()
        {
            var client = _fixture.Client;
            var bucket = _fixture.MultiVersionBucket;
            var name = IdGenerator.FromGuid();
            var contentType = "application/octet-stream";
            var source1 = GenerateData(100);
            var firstVersion = client.UploadObject(bucket, name, contentType, source1);
            ValidateData(_fixture.MultiVersionBucket, name, source1);
            var source2 = GenerateData(50);
            firstVersion.ContentType = "application/x-replaced";

            // Clear hash and cache information, as we're changing the data.
            firstVersion.Crc32c = null;
            firstVersion.ETag = null;
            firstVersion.Md5Hash = null;
            var secondVersion = client.UploadObject(firstVersion, source2);
            ValidateData(_fixture.MultiVersionBucket, name, source2);
            Assert.NotEqual(firstVersion.Generation, secondVersion.Generation);
            Assert.Equal(firstVersion.ContentType, secondVersion.ContentType); // The modified content type should stick

            // When we ask for the first generation, we get the original data back.
            var firstGenerationData = new MemoryStream();
            client.DownloadObject(firstVersion, firstGenerationData, new DownloadObjectOptions { Generation = firstVersion.Generation }, null);
            Assert.Equal(source1.ToArray(), firstGenerationData.ToArray());
        }

        [Fact]
        public void UploadObjectIfGenerationMatch_NewFile()
        {
            var stream = GenerateData(50);
            var name = IdGenerator.FromGuid();
            var exception = Assert.Throws<GoogleApiException>(() => _fixture.Client.UploadObject(
                _fixture.MultiVersionBucket, name, "", stream,
                new UploadObjectOptions { IfGenerationMatch = 100 }, null));
        }

        [Fact]
        public void UploadObjectIfGenerationMatch_Matching()
        {
            var existing = GetExistingObject();
            var stream = GenerateData(50);
            _fixture.Client.UploadObject(existing, stream,
                new UploadObjectOptions { IfGenerationMatch = existing.Generation }, null);
        }

        [Fact]
        public void UploadObjectIfGenerationMatch_NotMatching()
        {
            var existing = GetExistingObject();
            var stream = GenerateData(50);
            var exception = Assert.Throws<GoogleApiException>(() => _fixture.Client.UploadObject(existing, stream,
                new UploadObjectOptions { IfGenerationMatch = existing.Generation + 1 }, null));
            Assert.Equal(HttpStatusCode.PreconditionFailed, exception.HttpStatusCode);
        }

        [Fact]
        public void UploadObjectIfGenerationNotMatch_Matching()
        {
            var existing = GetExistingObject();
            var stream = GenerateData(50);
            var exception = Assert.Throws<GoogleApiException>(() => _fixture.Client.UploadObject(existing, stream,
                new UploadObjectOptions { IfGenerationNotMatch = existing.Generation }, null));
            Assert.Equal(HttpStatusCode.NotModified, exception.HttpStatusCode);
        }

        [Fact]
        public void UploadObjectIfGenerationNotMatch_NotMatching()
        {
            var existing = GetExistingObject();
            var stream = GenerateData(50);
            _fixture.Client.UploadObject(existing, stream,
                new UploadObjectOptions { IfGenerationNotMatch = existing.Generation + 1 }, null);
        }

        [Fact]
        public void UploadObject_IfGenerationMatchAndNotMatch()
        {
            Assert.Throws<ArgumentException>(() => _fixture.Client.UploadObject(_fixture.MultiVersionBucket, IdGenerator.FromGuid(), "", new MemoryStream(),
                new UploadObjectOptions { IfGenerationMatch = 1, IfGenerationNotMatch = 2 },
                null));
        }

        [Fact]
        public void UploadObjectIfMetagenerationMatch_Matching()
        {
            var existing = GetExistingObject();
            var stream = GenerateData(50);
            _fixture.Client.UploadObject(existing, stream,
                new UploadObjectOptions { IfMetagenerationMatch = existing.Metageneration }, null);
        }

        [Fact]
        public void UploadObjectIfMetagenerationMatch_NotMatching()
        {
            var existing = GetExistingObject();
            var stream = GenerateData(50);
            var exception = Assert.Throws<GoogleApiException>(() => _fixture.Client.UploadObject(existing, stream,
                new UploadObjectOptions { IfMetagenerationMatch = existing.Metageneration + 1 }, null));
            Assert.Equal(HttpStatusCode.PreconditionFailed, exception.HttpStatusCode);
        }

        [Fact]
        public void UploadObjectIfMetagenerationNotMatch_Matching()
        {
            var existing = GetExistingObject();
            var stream = GenerateData(50);
            var exception = Assert.Throws<GoogleApiException>(() => _fixture.Client.UploadObject(existing, stream,
                new UploadObjectOptions { IfMetagenerationNotMatch = existing.Metageneration }, null));
            Assert.Equal(HttpStatusCode.NotModified, exception.HttpStatusCode);
        }

        [Fact]
        public void UploadObjectIfMetagenerationNotMatch_NotMatching()
        {
            var existing = GetExistingObject();
            var stream = GenerateData(50);
            _fixture.Client.UploadObject(existing, stream,
                new UploadObjectOptions { IfMetagenerationNotMatch = existing.Metageneration + 1 }, null);
        }

        [Fact]
        public void UploadObject_IfMetagenerationMatchAndNotMatch()
        {
            Assert.Throws<ArgumentException>(() => _fixture.Client.UploadObject(_fixture.MultiVersionBucket, IdGenerator.FromGuid(), "", new MemoryStream(),
                new UploadObjectOptions { IfMetagenerationMatch = 1, IfMetagenerationNotMatch = 2 },
                null));
        }

        [Fact]
        public void UploadObject_NullContentType()
        {
            _fixture.Client.UploadObject(_fixture.MultiVersionBucket, IdGenerator.FromGuid(), null, new MemoryStream());
        }

        [Fact]
        public void UploadObject_InvalidHash_None()
        {
            var client = StorageClient.Create();
            var interceptor = new BreakUploadInterceptor();
            client.Service.HttpClient.MessageHandler.AddExecuteInterceptor(interceptor);
            var stream = GenerateData(50);
            var name = IdGenerator.FromGuid();
            var bucket = _fixture.MultiVersionBucket;
            var options = new UploadObjectOptions { UploadValidationMode = UploadValidationMode.None };
            // Upload succeeds despite the data being broken.
            client.UploadObject(bucket, name, null, stream, options);
            // The object should contain our "wrong" bytes.
            ValidateData(bucket, name, new MemoryStream(interceptor.UploadedBytes));
        }

        [Fact]
        public void UploadObject_InvalidHash_ThrowOnly()
        {
            var client = StorageClient.Create();
            var interceptor = new BreakUploadInterceptor();
            client.Service.HttpClient.MessageHandler.AddExecuteInterceptor(interceptor);
            var stream = GenerateData(50);
            var name = IdGenerator.FromGuid();
            var bucket = _fixture.MultiVersionBucket;
            var options = new UploadObjectOptions { UploadValidationMode = UploadValidationMode.ThrowOnly };
            Assert.Throws<UploadValidationException>(() => client.UploadObject(bucket, name, null, stream, options));
            // We don't delete the object, so it's still present.
            ValidateData(bucket, name, new MemoryStream(interceptor.UploadedBytes));
        }

        [Fact]
        public void UploadObject_InvalidHash_DeleteAndThrow()
        {
            var client = StorageClient.Create();
            var interceptor = new BreakUploadInterceptor();
            client.Service.HttpClient.MessageHandler.AddExecuteInterceptor(interceptor);
            var stream = GenerateData(50);
            var name = IdGenerator.FromGuid();
            var bucket = _fixture.MultiVersionBucket;
            var options = new UploadObjectOptions { UploadValidationMode = UploadValidationMode.DeleteAndThrow };
            Assert.Throws<UploadValidationException>(() => client.UploadObject(bucket, name, null, stream, options));
            var notFound = Assert.Throws<GoogleApiException>(() => _fixture.Client.GetObject(bucket, name));
            Assert.Equal(HttpStatusCode.NotFound, notFound.HttpStatusCode);
        }

        [Fact]
        public void UploadObject_InvalidHash_DeleteAndThrow_DeleteFails()
        {
            var client = StorageClient.Create();
            var interceptor = new BreakUploadInterceptor();
            client.Service.HttpClient.MessageHandler.AddExecuteInterceptor(interceptor);
            client.Service.HttpClient.MessageHandler.AddExecuteInterceptor(new BreakDeleteInterceptor());
            var stream = GenerateData(50);
            var name = IdGenerator.FromGuid();
            var bucket = _fixture.MultiVersionBucket;
            var options = new UploadObjectOptions { UploadValidationMode = UploadValidationMode.DeleteAndThrow };
            var ex = Assert.Throws<UploadValidationException>(() => client.UploadObject(bucket, name, null, stream, options));
            Assert.NotNull(ex.AdditionalFailures);
            // The deletion failed, so the uploaded object still exists.
            ValidateData(bucket, name, new MemoryStream(interceptor.UploadedBytes));
        }

        [Fact]
        public async Task UploadObjectAsync_InvalidHash_None()
        {
            var client = StorageClient.Create();
            var interceptor = new BreakUploadInterceptor();
            client.Service.HttpClient.MessageHandler.AddExecuteInterceptor(interceptor);
            var stream = GenerateData(50);
            var name = IdGenerator.FromGuid();
            var bucket = _fixture.MultiVersionBucket;
            var options = new UploadObjectOptions { UploadValidationMode = UploadValidationMode.None };
            // Upload succeeds despite the data being broken.
            await client.UploadObjectAsync(bucket, name, null, stream, options);
            // The object should contain our "wrong" bytes.
            ValidateData(bucket, name, new MemoryStream(interceptor.UploadedBytes));
        }

        [Fact]
        public async Task UploadObjectAsync_InvalidHash_ThrowOnly()
        {
            var client = StorageClient.Create();
            var interceptor = new BreakUploadInterceptor();
            client.Service.HttpClient.MessageHandler.AddExecuteInterceptor(interceptor);
            var stream = GenerateData(50);
            var name = IdGenerator.FromGuid();
            var bucket = _fixture.MultiVersionBucket;
            var options = new UploadObjectOptions { UploadValidationMode = UploadValidationMode.ThrowOnly };
            await Assert.ThrowsAsync<UploadValidationException>(() => client.UploadObjectAsync(bucket, name, null, stream, options));
            // We don't delete the object, so it's still present.
            ValidateData(bucket, name, new MemoryStream(interceptor.UploadedBytes));
        }

        [Fact]
        public async Task UploadObjectAsync_InvalidHash_DeleteAndThrow()
        {
            var client = StorageClient.Create();
            var interceptor = new BreakUploadInterceptor();
            client.Service.HttpClient.MessageHandler.AddExecuteInterceptor(interceptor);

            var stream = GenerateData(50);
            var name = IdGenerator.FromGuid();
            var bucket = _fixture.MultiVersionBucket;
            var options = new UploadObjectOptions { UploadValidationMode = UploadValidationMode.DeleteAndThrow };
            await Assert.ThrowsAsync<UploadValidationException>(() => client.UploadObjectAsync(bucket, name, null, stream, options));
            var notFound = await Assert.ThrowsAsync<GoogleApiException>(() => _fixture.Client.GetObjectAsync(bucket, name));
            Assert.Equal(HttpStatusCode.NotFound, notFound.HttpStatusCode);
        }

        [Fact]
        public async Task UploadObjectAsync_InvalidHash_DeleteAndThrow_DeleteFails()
        {
            var client = StorageClient.Create();
            var interceptor = new BreakUploadInterceptor();
            client.Service.HttpClient.MessageHandler.AddExecuteInterceptor(interceptor);
            client.Service.HttpClient.MessageHandler.AddExecuteInterceptor(new BreakDeleteInterceptor());
            var stream = GenerateData(50);
            var name = IdGenerator.FromGuid();
            var bucket = _fixture.MultiVersionBucket;
            var options = new UploadObjectOptions { UploadValidationMode = UploadValidationMode.DeleteAndThrow };
            var ex = await Assert.ThrowsAsync<UploadValidationException>(() => client.UploadObjectAsync(bucket, name, null, stream, options));
            Assert.NotNull(ex.AdditionalFailures);
            // The deletion failed, so the uploaded object still exists.
            ValidateData(bucket, name, new MemoryStream(interceptor.UploadedBytes));
        }

        [Fact]
        public async Task InitiateUploadSessionAsync_NegativeLength()
        {
            var client = _fixture.Client;
            var name = IdGenerator.FromGuid();
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => client.InitiateUploadSessionAsync(_fixture.SingleVersionBucket, name, contentType: null, contentLength: -5));
        }

        [Fact]
        public async Task InitiateUploadSessionAsync_ZeroLength()
        {
            var client = _fixture.Client;
            var name = IdGenerator.FromGuid();
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => client.InitiateUploadSessionAsync(_fixture.SingleVersionBucket, name, contentType: null, contentLength: 0));
        }

        [Theory]
        [InlineData(false)] // contentLength = null
        [InlineData(true)]  // contentLength = correct length
        public async Task InitiateUploadSessionAsyncThenUpload_NullOrCorrectLength(bool specifyLength)
        {
            var client = _fixture.Client;
            var bucket = _fixture.SingleVersionBucket;
            var name = IdGenerator.FromGuid();
            var stream = GenerateData(50);
            long? contentLength = specifyLength ? stream.Length : null;
            var uploadUri = await client.InitiateUploadSessionAsync(bucket, name, null, contentLength);
            var upload = ResumableUpload.CreateFromUploadUri(uploadUri, stream);
            var progress = await upload.UploadAsync();
            Assert.Equal(UploadStatus.Completed, progress.Status);
            ValidateData(bucket, name, stream);
        }

        [Theory]
        [InlineData(1)]  // We specify a larger length than we upload
        [InlineData(-1)] // We specify a shorter length than we upload
        public async Task InitiateUploadSessionAsyncThenUpload_IncorrectLength(int lengthDelta)
        {
            var client = _fixture.Client;
            var bucket = _fixture.SingleVersionBucket;
            var name = IdGenerator.FromGuid();
            var stream = GenerateData(50);
            long? contentLength = stream.Length + lengthDelta;
            var uploadUri = await client.InitiateUploadSessionAsync(bucket, name, null, contentLength);
            var upload = ResumableUpload.CreateFromUploadUri(uploadUri, stream);
            var progress = await upload.UploadAsync();
            Assert.Equal(UploadStatus.Failed, progress.Status);
        }

        [Fact]
        public async Task ManualChunkUpload_MultiChunk_Sync_Success()
        {
            var client = _fixture.Client;
            var bucket = _fixture.SingleVersionBucket;
            var name = IdGenerator.FromGuid();

            int chunk1Size = 256 * 1024; // 256 KiB
            int chunk2Size = 512 * 1024; // 512 KiB
            int chunk3Size = 100;        // Final chunk (arbitrary size)
            int totalSize = chunk1Size + chunk2Size + chunk3Size;

            var fullData = GenerateData(totalSize);
            byte[] fullBytes = fullData.ToArray();

            var chunk1Stream = new MemoryStream(fullBytes, 0, chunk1Size, writable: false);
            var chunk2Stream = new MemoryStream(fullBytes, chunk1Size, chunk2Size, writable: false);
            var chunk3Stream = new MemoryStream(fullBytes, chunk1Size + chunk2Size, chunk3Size, writable: false);

            var uploadUri = await client.InitiateUploadSessionAsync(bucket, name, "application/octet-stream", contentLength: null);

            // Chunk 1
            var progress1 = client.UploadChunk(uploadUri, chunk1Stream, isFinalChunk: false, rangeStart: 0);
            Assert.Equal(UploadStatus.Uploading, progress1.Status);
            Assert.Equal(chunk1Size, progress1.BytesSent);

            // Query upload status and committed byte offset on the server
            var status1 = client.QueryUploadStatus(uploadUri);
            Assert.Equal(chunk1Size, status1.BytesSent);

            // Chunk 2 (using explicit rangeStart to avoid extra status query)
            var progress2 = client.UploadChunk(uploadUri, chunk2Stream, isFinalChunk: false, rangeStart: chunk1Size);
            Assert.Equal(UploadStatus.Uploading, progress2.Status);
            Assert.Equal(chunk1Size + chunk2Size, progress2.BytesSent);

            // Chunk 3 (Final)
            var progress3 = client.UploadChunk(uploadUri, chunk3Stream, isFinalChunk: true);
            Assert.Equal(UploadStatus.Completed, progress3.Status);
            Assert.Equal(totalSize, progress3.BytesSent);

            ValidateData(bucket, name, fullData);
        }

        [Fact]
        public async Task ManualChunkUpload_MultiChunk_Success()
        {
            var client = _fixture.Client;
            var bucket = _fixture.SingleVersionBucket;
            var name = IdGenerator.FromGuid();

            int chunk1Size = 256 * 1024; // 256 KiB
            int chunk2Size = 512 * 1024; // 512 KiB
            int chunk3Size = 100;        // Final chunk (arbitrary size)
            int totalSize = chunk1Size + chunk2Size + chunk3Size;

            var fullData = GenerateData(totalSize);
            byte[] fullBytes = fullData.ToArray();

            var chunk1Stream = new MemoryStream(fullBytes, 0, chunk1Size, writable: false);
            var chunk2Stream = new MemoryStream(fullBytes, chunk1Size, chunk2Size, writable: false);
            var chunk3Stream = new MemoryStream(fullBytes, chunk1Size + chunk2Size, chunk3Size, writable: false);

            var uploadUri = await client.InitiateUploadSessionAsync(bucket, name, "application/octet-stream", contentLength: null);

            // Chunk 1
            var progress1 = await client.UploadChunkAsync(uploadUri, chunk1Stream, isFinalChunk: false, rangeStart: 0);
            Assert.Equal(UploadStatus.Uploading, progress1.Status);
            Assert.Equal(chunk1Size, progress1.BytesSent);

            // Query upload status and committed byte offset on the server (in-progress)
            var status1 = await client.QueryUploadStatusAsync(uploadUri);
            Assert.Equal(UploadStatus.Uploading, status1.Status);
            Assert.Equal(chunk1Size, status1.BytesSent);

            // Chunk 2 (using explicit rangeStart from status1.BytesSent to avoid extra status query)
            var progress2 = await client.UploadChunkAsync(uploadUri, chunk2Stream, isFinalChunk: false, rangeStart: status1.BytesSent);
            Assert.Equal(UploadStatus.Uploading, progress2.Status);
            Assert.Equal(chunk1Size + chunk2Size, progress2.BytesSent);

            // Chunk 3 (Final)
            var progress3 = await client.UploadChunkAsync(uploadUri, chunk3Stream, isFinalChunk: true);
            Assert.Equal(UploadStatus.Completed, progress3.Status);
            Assert.Equal(totalSize, progress3.BytesSent);

            // Query status after completion
            var finalStatus = await client.QueryUploadStatusAsync(uploadUri);
            Assert.Equal(UploadStatus.Completed, finalStatus.Status);

            ValidateData(bucket, name, fullData);
        }

        [Fact]
        public async Task ManualChunkUpload_FinalizeUploadAsync_Success()
        {
            var client = _fixture.Client;
            var bucket = _fixture.SingleVersionBucket;
            var name = IdGenerator.FromGuid();

            int chunk1Size = 256 * 1024; // 256 KiB
            var chunk1Data = GenerateData(chunk1Size);

            var uploadUri = await client.InitiateUploadSessionAsync(bucket, name, "application/octet-stream", contentLength: null);

            // Upload 256 KiB as intermediate chunk
            var progress1 = await client.UploadChunkAsync(uploadUri, chunk1Data, isFinalChunk: false, rangeStart: 0);
            Assert.Equal(UploadStatus.Uploading, progress1.Status);
            Assert.Equal(chunk1Size, progress1.BytesSent);

            // Finalize upload with zero-byte finalization
            var progressFinal = await client.FinalizeUploadAsync(uploadUri, totalSize: chunk1Size);
            Assert.Equal(UploadStatus.Completed, progressFinal.Status);
            Assert.Equal(chunk1Size, progressFinal.BytesSent);

            ValidateData(bucket, name, chunk1Data);
        }

        [Fact]
        public async Task ManualChunkUpload_FinalizeUpload_Success()
        {
            var client = _fixture.Client;
            var bucket = _fixture.SingleVersionBucket;
            var name = IdGenerator.FromGuid();

            int chunk1Size = 256 * 1024; // 256 KiB
            var chunk1Data = GenerateData(chunk1Size);

            var uploadUri = await client.InitiateUploadSessionAsync(bucket, name, "application/octet-stream", contentLength: null);

            // Upload 256 KiB as intermediate chunk
            var progress1 = client.UploadChunk(uploadUri, chunk1Data, isFinalChunk: false, rangeStart: 0);
            Assert.Equal(UploadStatus.Uploading, progress1.Status);
            Assert.Equal(chunk1Size, progress1.BytesSent);

            // Finalize upload with zero-byte finalization
            var progressFinal = client.FinalizeUpload(uploadUri, totalSize: chunk1Size);
            Assert.Equal(UploadStatus.Completed, progressFinal.Status);
            Assert.Equal(chunk1Size, progressFinal.BytesSent);

            ValidateData(bucket, name, chunk1Data);
        }

        [Fact]
        public async Task ManualChunkUpload_InvalidIntermediateChunkSize_Sync_Fails()
        {
            var client = _fixture.Client;
            var bucket = _fixture.SingleVersionBucket;
            var name = IdGenerator.FromGuid();
            var stream = GenerateData(100); // 100 bytes is not a multiple of 256 KiB

            var uploadUri = await client.InitiateUploadSessionAsync(bucket, name, "application/octet-stream", contentLength: null);

            var progress = client.UploadChunk(uploadUri, stream, isFinalChunk: false);

            Assert.Equal(UploadStatus.Failed, progress.Status);
            Assert.IsType<ArgumentException>(progress.Exception);
        }

        [Fact]
        public async Task ManualChunkUpload_InvalidIntermediateChunkSize_Async_Fails()
        {
            var client = _fixture.Client;
            var bucket = _fixture.SingleVersionBucket;
            var name = IdGenerator.FromGuid();
            var stream = GenerateData(100); // 100 bytes is not a multiple of 256 KiB

            var uploadUri = await client.InitiateUploadSessionAsync(bucket, name, "application/octet-stream", contentLength: null);

            var progress = await client.UploadChunkAsync(uploadUri, stream, isFinalChunk: false);

            Assert.Equal(UploadStatus.Failed, progress.Status);
            Assert.IsType<ArgumentException>(progress.Exception);
        }

        [Fact]
        public async Task ManualChunkUpload_ChunkAfterFinalizationWithoutRangeStart_ReturnsFailed()
        {
            var client = _fixture.Client;
            var bucket = _fixture.SingleVersionBucket;
            var name = IdGenerator.FromGuid();
            var data = GenerateData(100);

            var uploadUri = await client.InitiateUploadSessionAsync(bucket, name, "application/octet-stream", contentLength: null);
            var completed = await client.UploadChunkAsync(uploadUri, data, isFinalChunk: true, rangeStart: 0);
            Assert.Equal(UploadStatus.Completed, completed.Status);

            // A late chunk without rangeStart must not be reported as uploaded.
            var late = GenerateData(256 * 1024);
            var progress = await client.UploadChunkAsync(uploadUri, late, isFinalChunk: false);

            Assert.Equal(UploadStatus.Failed, progress.Status);
            Assert.IsType<InvalidOperationException>(progress.Exception);
            Assert.Equal(100, progress.BytesSent);
            ValidateData(bucket, name, data);
        }

        [Fact]
        public async Task ManualChunkUpload_ChunkAfterFinalizationWithoutRangeStart_Sync_ReturnsFailed()
        {
            var client = _fixture.Client;
            var bucket = _fixture.SingleVersionBucket;
            var name = IdGenerator.FromGuid();
            var data = GenerateData(100);

            var uploadUri = await client.InitiateUploadSessionAsync(bucket, name, "application/octet-stream", contentLength: null);
            var completed = client.UploadChunk(uploadUri, data, isFinalChunk: true, rangeStart: 0);
            Assert.Equal(UploadStatus.Completed, completed.Status);

            var late = GenerateData(256 * 1024);
            var progress = client.UploadChunk(uploadUri, late, isFinalChunk: false);

            Assert.Equal(UploadStatus.Failed, progress.Status);
            Assert.IsType<InvalidOperationException>(progress.Exception);
            ValidateData(bucket, name, data);
        }

        private class BreakUploadInterceptor : IHttpExecuteInterceptor
        {
            internal byte[] UploadedBytes { get; set; }

            public async Task InterceptAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                // We only care about Put requests, as that's what upload uses.
                if (request.Method != HttpMethod.Put)
                {
                    return;
                }
                var originalContent = request.Content;
                var bytes = await originalContent.ReadAsByteArrayAsync().ConfigureAwait(false);
                // Unlikely, but if we get an empty request, just leave it alone.
                if (bytes.Length == 0)
                {
                    return;
                }
                bytes[0]++;
                request.Content = new ByteArrayContent(bytes);
                UploadedBytes = bytes;
                foreach (var header in originalContent.Headers)
                {
                    request.Content.Headers.Add(header.Key, header.Value);
                }
            }
        }

        private class BreakDeleteInterceptor : IHttpExecuteInterceptor
        {
            public Task InterceptAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                // We only care about Delete requests
                if (request.Method == HttpMethod.Delete)
                {
                    // Ugly but effective hack: replace the generation URL parameter so that we add a leading 9,
                    // so the generation we try to delete is the wrong one.
                    request.RequestUri = new Uri(request.RequestUri.ToString().Replace("generation=", "generation=9"));
                }
                return Task.FromResult(0);
            }
        }

        private Object GetExistingObject()
        {
            var obj = _fixture.Client.UploadObject(_fixture.MultiVersionBucket, IdGenerator.FromGuid(), "application/octet-stream", GenerateData(100));
            // Clear hash and cache information, ready for a new version.
            obj.Crc32c = null;
            obj.ETag = null;
            obj.Md5Hash = null;
            return obj;
        }
    }
}
