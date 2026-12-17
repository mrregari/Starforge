// Клиент Starforge: Vulkan-рендер редактора кораблей.
// Инициализация Vulkan, swapchain, шейдеры и цикл кадра построены по BRUTAL/samples/Demo/DemoVulkan.cs.
// Логика мира и камеры лежит в Engine и Scene/ShipBuilderScene.cs, ввод в Input/InputState.cs.
// Размер окна пока фиксирован: пересоздание swapchain будет добавлено отдельным этапом.

using System.Diagnostics;
using Brutal;
using Brutal.GlfwApi;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;
using Engine;
using GameShared.Content;
using Starforge.Client;
using Starforge.Client.Networking;

if (!Glfw.Init())
{
    var errorCode = Glfw.GetError(out var errorMessage);
    throw new InvalidOperationException($"Failed to initialize GLFW: {errorCode}, {errorMessage}");
}

_ = Vulkan.GetInstanceProcAddr;

try
{
    Run(args);
}
finally
{
    Glfw.Terminate();
}

static unsafe void Run(string[] args)
{
    Glfw.WindowHint(GlfwWindowHint.ClientApi, Glfw.Constants.GLFW_NO_API);
    Glfw.WindowHint(GlfwWindowHint.Resizable, Glfw.Constants.GLFW_FALSE);

    using var window = Glfw.CreateWindow(
        new GlfwWindow.CreateInfo { Title = "Starforge - редактор кораблей", Size = new int2(1280, 720) }
    );

    var input = new InputState();
    window.OnKey += (handle, key, _, action, _) =>
    {
        if (key == GlfwKey.Escape && action == GlfwKeyAction.Press)
            handle.ShouldClose = true;
        input.OnKey(key, action);
    };
    window.OnMouseButton += (_, button, action, _) => input.OnMouseButton(button, action);
    window.OnCursorPos += (_, position) => input.OnCursorPos(position.X, position.Y);
    window.OnScroll += (_, offset) => input.OnScroll(offset.Y);

    // Свободный курсор не нужен: луч выбора и установки идёт из центра экрана.
    window.SetInputMode(GlfwInputMode.Cursor, Glfw.Constants.GLFW_CURSOR_DISABLED);

    var instanceExtensions = new HashSet<string>();
    VulkanHelpers.AddPlatformRequiredExtensions(instanceExtensions);
    var glfwExtensions = Glfw.GetRequiredInstanceExtensions(out var glfwExtensionCount);
    for (var i = 0; i < glfwExtensionCount; i++)
        instanceExtensions.Add(Utf8.GetString(glfwExtensions[i]));

    using var instance = Vulkan.CreateInstance(
        new Instance.CreateInfo
        {
            AppInfo = new VkApplicationInfo { ApiVersion = (int)VulkanHelpers.Api.VERSION_1_3 },
            Flags = VulkanHelpers.GetPlatformRequiredInstanceCreateFlags(),
            EnabledExtensions = instanceExtensions,
            EnabledLayers = [],
        }
    );

    if (Glfw.CreateWindowSurface(instance.VkHandle, window, out var surfaceHandle) != (int)VkResult.Success)
        throw new InvalidOperationException("Failed to create a Vulkan surface for the window");
    var surface = new VkSurfaceKHR((nint)surfaceHandle);

    PhysicalDevice? physicalDevice = null;
    var queueFamily = -1;
    var selectedDeviceType = VkPhysicalDeviceType.Other;
    VkPhysicalDeviceType[] preferredDeviceTypes =
    [
        VkPhysicalDeviceType.DiscreteGpu,
        VkPhysicalDeviceType.IntegratedGpu,
        VkPhysicalDeviceType.VirtualGpu,
        VkPhysicalDeviceType.Cpu,
        VkPhysicalDeviceType.Other,
    ];

    foreach (var preferredType in preferredDeviceTypes)
    {
        foreach (var candidate in instance.PhysicalDevices)
        {
            if (candidate.Properties.DeviceType != preferredType)
                continue;

            for (var i = 0; i < candidate.QueueFamilyProperties.Length; i++)
            {
                var properties = candidate.QueueFamilyProperties[i];
                if (!properties.QueueFlags.HasFlag(VkQueueFlags.GraphicsBit))
                    continue;

                if (!candidate.GetSurfaceSupport((uint)i, surface))
                    continue;

                physicalDevice = candidate;
                queueFamily = i;
                selectedDeviceType = preferredType;
                break;
            }

            if (physicalDevice is not null)
                break;
        }

        if (physicalDevice is not null)
            break;
    }

    if (physicalDevice is null)
        throw new InvalidOperationException("Не найдено Vulkan-устройство с графической очередью и поддержкой поверхности окна.");

    Console.WriteLine($"Vulkan GPU: {physicalDevice.Properties.DeviceName} ({selectedDeviceType})");

    using var device = physicalDevice.CreateDevice(
        new Device.CreateInfo
        {
            QueueCreateInfos =
            [
                new VkDeviceQueueCreateInfo
                {
                    QueueFamilyIndex = (uint)queueFamily,
                    QueueCount = 1,
                    QueuePriorities = [1f],
                },
            ],
            EnabledExtensions = [VK.KHR_SWAPCHAIN_EXTENSION_NAME],
        }
    );

    var queue = device.GetQueue((uint)queueFamily, 0);
    using var allocator = device.CreateVmaAllocator(instance, physicalDevice);

    var capabilities = physicalDevice.GetSurfaceCapabilities(surface);
    var formats = physicalDevice.GetSurfaceFormats(surface);
    if (formats.Length == 0)
        throw new InvalidOperationException("Vulkan surface не поддерживает ни одного формата изображения.");

    var format = formats[0].Format;
    var extent = capabilities.CurrentExtent;
    if (extent.Width == uint.MaxValue)
        extent = new VkExtent2D(1280, 720);

    var presentModes = physicalDevice.GetSurfacePresentModes(surface);
    var presentMode = presentModes.Contains(VkPresentModeKHR.Mailbox)
        ? VkPresentModeKHR.Mailbox
        : VkPresentModeKHR.Fifo;

    uint imageCount = Math.Max(capabilities.MinImageCount + 1, 2);
    if (capabilities.MaxImageCount > 0)
        imageCount = Math.Min(imageCount, capabilities.MaxImageCount);

    var swapchain = device.CreateSwapchainKHR(
        new VkSwapchainCreateInfoKHR
        {
            Surface = surface,
            MinImageCount = imageCount,
            ImageFormat = format,
            ImageColorSpace = formats[0].ColorSpace,
            ImageExtent = extent,
            ImageArrayLayers = 1,
            ImageUsage = VkImageUsageFlags.ColorAttachmentBit,
            ImageSharingMode = VkSharingMode.Exclusive,
            PreTransform = capabilities.CurrentTransform,
            CompositeAlpha = VkCompositeAlphaFlagsKHR.OpaqueBitKHR,
            PresentMode = presentMode,
            Clipped = true,
        },
        null
    );

    var images = device.GetSwapchainImagesKHR(swapchain);
    var imageViews = images.Select(image => device.CreateImageView(
        new VkImageViewCreateInfo
        {
            Image = image,
            ViewType = VkImageViewType.Image2D,
            Format = format,
            Components = VkComponentMapping.Identity,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                BaseMipLevel = 0,
                LevelCount = 1,
                BaseArrayLayer = 0,
                LayerCount = 1,
            },
        },
        null
    )).ToArray();

    const VkFormat depthFormat = VkFormat.D32Sfloat;
    var depthImage = allocator.CreateImage(
        new VkImageCreateInfo
        {
            ImageType = VkImageType.Image2D,
            Format = depthFormat,
            Extent = new VkExtent3D(extent.Width, extent.Height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = VkSampleCountFlags.Count1Bit,
            Tiling = VkImageTiling.Optimal,
            Usage = VkImageUsageFlags.DepthStencilAttachmentBit,
            SharingMode = VkSharingMode.Exclusive,
            InitialLayout = VkImageLayout.Undefined,
        },
        new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.AutoPreferDevice },
        out var depthAllocation
    );
    var depthView = device.CreateImageView(
        new VkImageViewCreateInfo
        {
            Image = depthImage.VkImage,
            ViewType = VkImageViewType.Image2D,
            Format = depthFormat,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.DepthBit,
                BaseMipLevel = 0,
                LevelCount = 1,
                BaseArrayLayer = 0,
                LayerCount = 1,
            },
        },
        null
    );

    var content = ContentLoader.Load();
    TcpGameClient? networkClient = null;
    string? host = null;
    int port = 7777;
    for (int i = 0; i < args.Length; i++)
    {
        if (args[i] == "--connect" && i + 1 < args.Length)
            host = args[++i];
        else if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[++i], out int parsedPort))
            port = parsedPort;
    }

    if (!string.IsNullOrWhiteSpace(host))
        networkClient = await TcpGameClient.ConnectAsync(host, port, content.Hash);

    using (networkClient)
    {
        var scene = new ShipBuilderScene(content.Blocks, networkClient);
        var shaderStages = new ShaderStageCollection(
            [
                Presets.ShaderStage.Vertex(
                    CompileShader(
                        """
                        #version 450
                        layout(push_constant) uniform Push
                        {
                            mat4 mvp;
                            vec4 color;
                            vec4 lightTint;
                        } pc;
                        layout(location = 0) in vec3 position;
                        layout(location = 1) in vec3 normal;
                        layout(location = 0) out vec3 vNormal;
                        void main()
                        {
                            gl_Position = pc.mvp * vec4(position, 1.0);
                            vNormal = normal;
                        }
                        """u8,
                        ShaderKind.VertexShader
                    )
                ),
                Presets.ShaderStage.Fragment(
                    CompileShader(
                        """
                        #version 450
                        layout(push_constant) uniform Push
                        {
                            mat4 mvp;
                            vec4 color;
                            vec4 lightTint;
                        } pc;
                        layout(location = 0) in vec3 vNormal;
                        layout(location = 0) out vec4 outColor;
                        void main()
                        {
                            float diffuse = max(dot(normalize(vNormal), normalize(pc.lightTint.xyz)), 0.0);
                            vec3 lit = pc.color.rgb * (0.35 + 0.65 * diffuse);
                            outColor = vec4(mix(lit, vec3(1.0), pc.lightTint.w), 1.0);
                        }
                        """u8,
                        ShaderKind.FragmentShader
                    )
                ),
            ],
            null
        );

        var vertexInput = new VertexInput(1, 2).AddBindingWithAttributes<Vertex>(0, 0, VkVertexInputRate.Vertex);
        var viewport = new VkViewport
        {
            Width = extent.Width,
            Height = extent.Height,
            MaxDepth = 1,
        };
        var scissor = new VkRect2D(extent);
        var viewportState = new VkPipelineViewportStateCreateInfo
        {
            ViewportCount = 1,
            Viewports = &viewport,
            ScissorCount = 1,
            Scissors = &scissor,
        };
        var rendering = new VkPipelineRenderingCreateInfo
        {
            ColorAttachmentCount = 1,
            ColorAttachmentFormats = &format,
            DepthAttachmentFormat = depthFormat,
        };

        var pushRange = new VkPushConstantRange
        {
            StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
            Offset = (ByteSize32)0,
            Size = (ByteSize32)sizeof(DrawItem),
        };
        var pipelineLayout = device.CreatePipelineLayout([], [pushRange], null);
        var pipeline = device.CreateGraphicsPipeline(
            VkPipelineCache.NullHandle,
            new VkGraphicsPipelineCreateInfo
            {
                Next = &rendering,
                StageCount = shaderStages.Count,
                Stages = shaderStages,
                VertexInputState = vertexInput,
                InputAssemblyState = Presets.InputAssembly.TriangleList,
                ViewportState = &viewportState,
                RasterizationState = Presets.Rasterization.Fill.CullNone,
                MultisampleState = Presets.Multisample.None,
                ColorBlendState = Presets.BlendState.BlendNone,
                DepthStencilState = Presets.DepthStencil.DepthTestWrite,
                Layout = pipelineLayout,
            },
            null
        );

        var commandPool = device.CreateCommandPool(
            new VkCommandPoolCreateInfo
            {
                QueueFamilyIndex = (uint)queueFamily,
                Flags = VkCommandPoolCreateFlags.ResetCommandBufferBit,
            },
            null
        );
        var commandBuffer = device.AllocateCommandBuffer(
            new VkCommandBufferAllocateInfo { CommandPool = commandPool, Level = VkCommandBufferLevel.Primary }
        );

        var imageAvailable = device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);
        var renderFinished = images.Select(_ => device.CreateSemaphore(new VkSemaphoreCreateInfo(), null)).ToArray();
        var frameFence = device.CreateFence(VkFenceCreateFlags.SignaledBit, null);

        void TransitionImage(
            VkImage image,
            VkImageLayout from,
            VkImageLayout to,
            VkPipelineStageFlags srcStage,
            VkPipelineStageFlags dstStage,
            VkAccessFlags srcAccess,
            VkAccessFlags dstAccess,
            VkImageSubresourceRange subresourceRange)
        {
            commandBuffer.PipelineBarrier(
                srcStage,
                dstStage,
                VkDependencyFlags.None,
                [],
                [],
                [
                    new VkImageMemoryBarrier
                    {
                        SrcAccessMask = srcAccess,
                        DstAccessMask = dstAccess,
                        OldLayout = from,
                        NewLayout = to,
                        SrcQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                        DstQueueFamilyIndex = VK.QUEUE_FAMILY_IGNORED,
                        Image = image,
                        SubresourceRange = subresourceRange,
                    },
                ]
            );
        }

        var loop = new FixedStepLoop();
        var clock = Stopwatch.StartNew();
        double lastTime = 0;
        var drawList = new List<DrawItem>(4096);

        while (!window.ShouldClose)
        {
            Glfw.PollEvents();

            var now = clock.Elapsed.TotalSeconds;
            var deltaSeconds = (float)(now - lastTime);
            lastTime = now;
            scene.Update(input, deltaSeconds);
            loop.Advance(deltaSeconds, step => scene.FixedUpdate((float)step));
            scene.BuildDrawList(extent.Width / (float)extent.Height, drawList);

            device.WaitForFence(frameFence, -1);
            device.ResetFences([frameFence]);

            device.AcquireNextImageKHR(swapchain, -1, imageAvailable, VkFence.NullHandle, out var imageIndex);
            var image = images[imageIndex];

            commandBuffer.Reset();
            commandBuffer.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);

            var depthRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.DepthBit,
                BaseMipLevel = 0,
                LevelCount = 1,
                BaseArrayLayer = 0,
                LayerCount = 1,
            };
            var colorRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                BaseMipLevel = 0,
                LevelCount = 1,
                BaseArrayLayer = 0,
                LayerCount = 1,
            };

            TransitionImage(
                depthImage.VkImage,
                VkImageLayout.Undefined,
                VkImageLayout.DepthStencilAttachmentOptimal,
                VkPipelineStageFlags.TopOfPipeBit,
                VkPipelineStageFlags.EarlyFragmentTestsBit | VkPipelineStageFlags.LateFragmentTestsBit,
                VkAccessFlags.None,
                VkAccessFlags.DepthStencilAttachmentReadBit | VkAccessFlags.DepthStencilAttachmentWriteBit,
                depthRange
            );

            TransitionImage(
                image,
                VkImageLayout.Undefined,
                VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags.ColorAttachmentOutputBit,
                VkPipelineStageFlags.ColorAttachmentOutputBit,
                VkAccessFlags.None,
                VkAccessFlags.ColorAttachmentWriteBit,
                colorRange
            );

            var colorAttachment = new VkRenderingAttachmentInfo
            {
                ImageView = imageViews[imageIndex],
                ImageLayout = VkImageLayout.ColorAttachmentOptimal,
                LoadOp = VkAttachmentLoadOp.Clear,
                StoreOp = VkAttachmentStoreOp.Store,
                ClearValue = new VkClearColorValue { Float32 = new float4(0.1f, 0.1f, 0.1f, 1.0f) },
            };
            var depthAttachment = new VkRenderingAttachmentInfo
            {
                ImageView = depthView.VkImageView,
                ImageLayout = VkImageLayout.DepthStencilAttachmentOptimal,
                LoadOp = VkAttachmentLoadOp.Clear,
                StoreOp = VkAttachmentStoreOp.DontCare,
                ClearValue = new VkClearDepthStencilValue { Depth = 1.0f, Stencil = 0 },
            };

            commandBuffer.BeginRendering(
                new VkRenderingInfo
                {
                    RenderArea = new VkRect2D(extent),
                    LayerCount = 1,
                    ColorAttachmentCount = 1,
                    ColorAttachments = &colorAttachment,
                    DepthAttachment = &depthAttachment,
                }
            );
            commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
            commandBuffer.BindVertexBuffers(0, [vertexBuffer], [new ByteSize64(0)]);
            commandBuffer.BindIndexBuffer(indexBuffer, new ByteSize64(0), VkIndexType.UInt32);

            foreach (var item in drawList)
            {
                commandBuffer.PushConstants(
                    pipelineLayout,
                    VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                    new ByteSize(0),
                    item
                );
                commandBuffer.DrawIndexed(indexCount, 1, 0, 0, 0);
            }

            commandBuffer.EndRendering();

            TransitionImage(
                image,
                VkImageLayout.ColorAttachmentOptimal,
                VkImageLayout.PresentSrcKHR,
                VkPipelineStageFlags.ColorAttachmentOutputBit,
                VkPipelineStageFlags.BottomOfPipeBit,
                VkAccessFlags.ColorAttachmentWriteBit,
                VkAccessFlags.None,
                colorRange
            );

            commandBuffer.End();

            var signalSemaphore = renderFinished[imageIndex];
            queue.Submit(
                [imageAvailable],
                [VkPipelineStageFlags.ColorAttachmentOutputBit],
                [commandBuffer],
                [signalSemaphore],
                frameFence
            );

            queue.PresentKHR(
                new VkPresentInfoKHR
                {
                    WaitSemaphoreCount = 1,
                    WaitSemaphores = &signalSemaphore,
                    SwapchainCount = 1,
                    Swapchains = &swapchain,
                    ImageIndices = &imageIndex,
                }
            );
        }

        device.WaitIdle();
        depthView.Dispose();
        depthImage.Dispose();

        allocator.DestroyBuffer(indexBuffer, indexAllocation);
        allocator.DestroyBuffer(vertexBuffer, vertexAllocation);
        device.DestroyVmaAllocator(allocator);
        device.DestroyFence(frameFence, null);
        device.DestroySemaphore(imageAvailable, null);
        foreach (var semaphore in renderFinished)
            device.DestroySemaphore(semaphore, null);
        device.DestroyCommandPool(commandPool, null);
        device.DestroyPipeline(pipeline, null);
        device.DestroyPipelineLayout(pipelineLayout, null);
        foreach (var imageView in imageViews)
            device.DestroyImageView(imageView, null);
        device.DestroySwapchainKHR(swapchain, null);
        instance.DestroySurfaceKHR(surface, null);
    }
}

struct Vertex(float3 position, float3 normal)
{
    public float3 Position = position;
    public float3 Normal = normal;
}
