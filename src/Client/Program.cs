using System.Text.Json;
// Клиент Starforge: Vulkan-рендер стройки корабля (блоки корабля, составной объект, свободная камера).
// Инициализация Vulkan, swapchain, шейдеры и цикл кадра построены по BRUTAL/samples/Demo/DemoVulkan.cs.
// Логика мира и камеры лежит в Engine и Scene/ShipBuilderScene.cs, ввод в Input/InputState.cs.
// Окно можно менять по размеру; swapchain и зависимые ресурсы пересоздаются при изменении framebuffer.

using System.Diagnostics;
using Brutal;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;
using Engine;
using Engine.Rendering;
using Engine.World;
using GameShared.Content;
using GameShared.Networking;
using GameShared.Security;
using Starforge.Client;
using Starforge.Client.Networking;

if (!Glfw.Init())
{
    var errorCode = Glfw.GetError(out var errorMessage);
    throw new InvalidOperationException($"Failed to initialize GLFW: {errorCode}, {errorMessage}");
}

// GLFW самостоятельно не находит загрузчик Vulkan из BRUTAL (libVulkanEx), поэтому сначала обращаемся к Vulkan.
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
    Glfw.WindowHint(GlfwWindowHint.Resizable, Glfw.Constants.GLFW_TRUE);

    // Окно объявлено первым, чтобы уничтожить его последним — после поверхности и графических ресурсов.
    using var window = Glfw.CreateWindow(
        new GlfwWindow.CreateInfo { Title = "Starforge - стройка корабля", Size = new int2(1280, 720) }
    );

    bool framebufferResized = false;
    window.OnFramebufferSize += (_, _) => framebufferResized = true;

    // Ввод: события окна складываются в InputState, игровой код читает их оттуда.
    var input = new InputState();
    window.OnKey += (_, key, _, action, _) => input.OnKey(key, action);
    window.OnMouseButton += (_, button, action, _) => input.OnMouseButton(button, action);
    window.OnCursorPos += (_, position) => input.OnCursorPos(position.X, position.Y);
    window.OnScroll += (_, offset) => input.OnScroll(offset.Y);

    // В полёте мышь всегда захвачена для mouselook; в верфи и во время UI-ввода курсор свободен.

    // Добавляем расширения Vulkan, необходимые текущей операционной системе.
    var instanceExtensions = new HashSet<string>();
    VulkanHelpers.AddPlatformRequiredExtensions(instanceExtensions);
    var glfwExtensions = Glfw.GetRequiredInstanceExtensions(out var glfwExtensionCount);
    for (var i = 0; i < glfwExtensionCount; i++)
        instanceExtensions.Add(Utf8.GetString(glfwExtensions[i]));

    using var instance = Vulkan.CreateInstance(
        new Instance.CreateInfo
        {
            // Используем динамический рендеринг Vulkan 1.3.
            AppInfo = new VkApplicationInfo { ApiVersion = (int)VulkanHelpers.Api.VERSION_1_3 },
            Flags = VulkanHelpers.GetPlatformRequiredInstanceCreateFlags(),
            EnabledExtensions = instanceExtensions,
            EnabledLayers = [],
        }
    );

    if (Glfw.CreateWindowSurface(instance.VkHandle, window, out var surfaceHandle) != (int)VkResult.Success)
        throw new InvalidOperationException("Failed to create a Vulkan surface for the window");
    var surface = new VkSurfaceKHR((nint)surfaceHandle);

    // Сначала ищем дискретную видеокарту, затем используем запасные варианты.
    // Очередь должна одновременно поддерживать отрисовку и показ изображения в окне.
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
            var properties = candidate.GetProperties();
            if (properties.DeviceType != preferredType)
                continue;

            var families = new VkQueueFamilyProperties[candidate.GetQueueFamilyProperties_Count()];
            candidate.GetQueueFamilyProperties_Write(families);

            for (var i = 0; i < families.Length; i++)
            {
                if ((families[i].QueueFlags & VkQueueFlags.GraphicsBit) != 0 && candidate.GetSurfaceSupportKHR(i, surface))
                {
                    physicalDevice = candidate;
                    queueFamily = i;
                    selectedDeviceType = properties.DeviceType;
                    break;
                }
            }

            if (physicalDevice is not null)
                break;
        }

        if (physicalDevice is not null)
            break;
    }

    if (physicalDevice is null)
        throw new InvalidOperationException(
            "No Vulkan device has a queue family that can draw and present to the window"
        );

    Console.WriteLine($"Vulkan GPU type: {selectedDeviceType}");

    var deviceExtensions = new HashSet<string>();
    VulkanHelpers.AddSwapchainExtensions(deviceExtensions);
    VulkanHelpers.AddMandatoryIfSupportedDeviceExtensions(deviceExtensions, physicalDevice);

    var priority = 1.0f;
    var vulkan13Features = new VkPhysicalDeviceVulkan13Features { DynamicRendering = true };

    using var device = physicalDevice.CreateDevice(
        new DeviceEx.CreateInfo
        {
            Extensions = deviceExtensions,
            QueueCreateInfos =
            [
                new VkDeviceQueueCreateInfo
                {
                    QueueFamilyIndex = queueFamily,
                    QueueCount = 1,
                    QueuePriorities = &priority,
                },
            ],
            Next = &vulkan13Features,
        }
    );

    var queue = device.GetQueue(queueFamily, 0);

    // Через VMA выделяем доступный CPU буфер вершин и записываем в него данные треугольника.
    var allocator = device.CreateVmaAllocator(
        new VmaAllocatorCreateInfo
        {
            Instance = instance,
            PhysicalDevice = physicalDevice,
            Device = device,
            VulkanApiVersion = (uint)VulkanHelpers.Api.VERSION_1_3,
        }
    );

    // Сцена стройки корабля создаёт куб; один и тот же куб рисуется для каждого блока.
    var content = ContentLoader.Load();
    var profileStore = new PlayerProfileStore();
    bool isLoginMenu = args.Length == 0;
    TcpGameClient? networkClient = null;

    if (!isLoginMenu)
    {
        string? host = null;
        int port = 7777;
        Guid? profileId = null;
        bool authFromStdin = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--connect":
                    if (host is not null || i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException("Использование: Starforge.Client --connect <host> [port] [--profile <guid>]");
                    host = args[++i];
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        if (!int.TryParse(args[i + 1], out port) || port is < 1 or > 65535)
                            throw new ArgumentException("Порт должен быть числом от 1 до 65535.");
                        i++;
                    }
                    break;

                case "--profile":
                    if (profileId.HasValue || i + 1 >= args.Length
                        || !Guid.TryParse(args[++i], out Guid parsedProfileId)
                        || parsedProfileId == Guid.Empty)
                        throw new ArgumentException("После --profile требуется корректный GUID профиля.");
                    profileId = parsedProfileId;
                    break;

                case "--auth-stdin":
                    if (authFromStdin)
                        throw new ArgumentException("Параметр --auth-stdin можно указать только один раз.");
                    authFromStdin = true;
                    break;

                default:
                    throw new ArgumentException(
                        "Использование: Starforge.Client --connect <host> [port] --profile <guid> --auth-stdin");
            }
        }

        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("Для подключения требуется --connect <host>.");

        PlayerProfile profile = profileId.HasValue
            ? profileStore.GetProfiles().FirstOrDefault(candidate => candidate.Id == profileId.Value)
                ?? throw new ArgumentException("Указанный локальный профиль не найден.")
            : profileStore.GetOrCreatePrimaryProfile();

        try
        {
            if (!authFromStdin)
                throw new ArgumentException("Для сетевого входа требуется защищённый канал учётных данных --auth-stdin.");

            string? credentialLine = Console.In.ReadLine();
            if (string.IsNullOrWhiteSpace(credentialLine) || credentialLine.Length > 4096)
                throw new InvalidOperationException("Лаунчер не передал данные учётной записи.");

            ClientLoginCredentials credentials = JsonSerializer.Deserialize<ClientLoginCredentials>(
                credentialLine,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new InvalidDataException("Лаунчер передал некорректные данные учётной записи.");

            string playerKeyPath = profileStore.GetPrivateKeyPath(profile.Id);

            // Сначала выполняется OPAQUE-проверка пароля доступа (если она включена на сервере),
            // затем защищённый транспорт используется для входа в аккаунт и проверки ключа устройства.
            networkClient = TcpGameClient.ConnectAsync(
                host,
                port,
                content.Hash,
                playerKeyPath: playerKeyPath,
                userName: credentials.UserName,
                password: credentials.Password,
                registerAccount: credentials.RegisterAccount,
                serverAccessPassword: credentials.ServerAccessPassword)
                .GetAwaiter().GetResult();

            Console.WriteLine($"Авторизация успешна: {credentials.UserName}.");
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Ошибка входа: {exception.Message}");
            throw;
        }
    }

    // Dispose order matters: release the client connection before stopping its local server.
    using var localServerProcess = new LocalServerProcessOwner();
    using var activeConnection = new ClientConnectionLifetime(networkClient);
    var scene = new ShipBuilderScene(content.Blocks, networkClient);
    Task<TcpGameClient>? interactiveLoginTask = null;
    string? interactiveLoginAccount = null;
    ClientLoginRequest? interactiveLoginRequest = null;
    bool interactiveLoginStartsLocalServer = false;
    scene.GetCubeGeometry(out var cubeVertexData, out var cubeIndexData);

    var cubeVertices = new Vertex[cubeVertexData.Length / 6];
    for (var i = 0; i < cubeVertices.Length; i++)
        cubeVertices[i] = new Vertex(
            new float3(cubeVertexData[i * 6], cubeVertexData[i * 6 + 1], cubeVertexData[i * 6 + 2]),
            new float3(cubeVertexData[i * 6 + 3], cubeVertexData[i * 6 + 4], cubeVertexData[i * 6 + 5])
        );

    ReadOnlySpan<Vertex> vertices = cubeVertices;
    var verticesSize = ByteSize.Of(vertices);

    allocator.CreateBuffer(
        new VkBufferCreateInfo { Size = verticesSize, Usage = VkBufferUsageFlags.VertexBufferBit },
        new VmaAllocationCreateInfo
        {
            Usage = VmaMemoryUsage.Auto,
            Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
        },
        out var vertexBuffer,
        out var vertexAllocation,
        out var vertexAllocationInfo
    );

    vertices.CopyTo(new Span<Vertex>((void*)vertexAllocationInfo.PMappedData, vertices.Length));
    allocator.FlushAllocation(vertexAllocation, ByteSize.Zero, verticesSize); // Для когерентной памяти эта операция ничего не меняет.

    // Индексы куба (36 штук) лежат в отдельном буфере: каждая вершина используется несколькими треугольниками.
    ReadOnlySpan<uint> indices = cubeIndexData;
    var indicesSize = ByteSize.Of(indices);

    allocator.CreateBuffer(
        new VkBufferCreateInfo { Size = indicesSize, Usage = VkBufferUsageFlags.IndexBufferBit },
        new VmaAllocationCreateInfo
        {
            Usage = VmaMemoryUsage.Auto,
            Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit,
        },
        out var indexBuffer,
        out var indexAllocation,
        out var indexAllocationInfo
    );

    indices.CopyTo(new Span<uint>((void*)indexAllocationInfo.PMappedData, indices.Length));
    allocator.FlushAllocation(indexAllocation, ByteSize.Zero, indicesSize);
    var indexCount = scene.CubeIndexCount;

    var adaptiveGpuMeshes = new Dictionary<int, (VkBuffer VertexBuffer, VmaAllocation VertexAllocation, VkBuffer IndexBuffer, VmaAllocation IndexAllocation, int IndexCount, long Revision)>();
    void UpdateAdaptiveGpuMesh(int meshId)
    {
        Mesh? mesh = scene.GetMesh(meshId, out long revision);
        if (adaptiveGpuMeshes.TryGetValue(meshId, out var current) && current.Revision == revision) return;
        if (adaptiveGpuMeshes.Remove(meshId, out current))
        {
            allocator.DestroyBuffer(current.IndexBuffer, current.IndexAllocation);
            allocator.DestroyBuffer(current.VertexBuffer, current.VertexAllocation);
        }
        if (mesh is null) return;
        ReadOnlySpan<MeshVertex> sourceVertices = mesh.Vertices.Span;
        var gpuVertices = new Vertex[sourceVertices.Length];
        for (int i = 0; i < sourceVertices.Length; i++)
        {
            MeshVertex vertex = sourceVertices[i];
            gpuVertices[i] = new Vertex(new float3(vertex.Position.X, vertex.Position.Y, vertex.Position.Z), new float3(vertex.Normal.X, vertex.Normal.Y, vertex.Normal.Z));
        }
        ReadOnlySpan<Vertex> adaptiveVertices = gpuVertices;
        var adaptiveVertexSize = ByteSize.Of(adaptiveVertices);
        allocator.CreateBuffer(new VkBufferCreateInfo { Size = adaptiveVertexSize, Usage = VkBufferUsageFlags.VertexBufferBit },
            new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto, Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit },
            out var adaptiveVertexBuffer, out var adaptiveVertexAllocation, out var adaptiveVertexInfo);
        adaptiveVertices.CopyTo(new Span<Vertex>((void*)adaptiveVertexInfo.PMappedData, adaptiveVertices.Length));
        allocator.FlushAllocation(adaptiveVertexAllocation, ByteSize.Zero, adaptiveVertexSize);
        ReadOnlySpan<uint> adaptiveIndices = mesh.Indices.Span;
        var adaptiveIndexSize = ByteSize.Of(adaptiveIndices);
        allocator.CreateBuffer(new VkBufferCreateInfo { Size = adaptiveIndexSize, Usage = VkBufferUsageFlags.IndexBufferBit },
            new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto, Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit },
            out var adaptiveIndexBuffer, out var adaptiveIndexAllocation, out var adaptiveIndexInfo);
        adaptiveIndices.CopyTo(new Span<uint>((void*)adaptiveIndexInfo.PMappedData, adaptiveIndices.Length));
        allocator.FlushAllocation(adaptiveIndexAllocation, ByteSize.Zero, adaptiveIndexSize);
        adaptiveGpuMeshes[meshId] = (adaptiveVertexBuffer, adaptiveVertexAllocation, adaptiveIndexBuffer, adaptiveIndexAllocation, mesh.IndexCount, revision);
    }

    // Создаём представление изображения для каждого изображения swapchain.
    var capabilities = physicalDevice.GetSurfaceCapabilitiesKHR(surface);

    // Значение -1 означает, что размер swapchain нужно выбрать по размеру framebuffer окна.
    var extent = capabilities.CurrentExtent;
    if (extent.Width == -1 && extent.Height == -1)
        extent = new VkExtent2D(
            Math.Clamp(window.FramebufferSize.X, capabilities.MinImageExtent.Width, capabilities.MaxImageExtent.Width),
            Math.Clamp(window.FramebufferSize.Y, capabilities.MinImageExtent.Height, capabilities.MaxImageExtent.Height)
        );

    // Запрашиваем двойную буферизацию с учётом ограничений поверхности; 0 означает отсутствие верхнего лимита.
    var imageCount = Math.Max(capabilities.MinImageCount, 2);
    if (capabilities.MaxImageCount > 0)
        imageCount = Math.Min(imageCount, capabilities.MaxImageCount);

    // Выбираем непрозрачный режим, если он поддерживается, иначе — первый доступный.
    VkCompositeAlphaFlagsKHR[] alphaModes =
    [
        VkCompositeAlphaFlagsKHR.OpaqueBitKHR,
        VkCompositeAlphaFlagsKHR.PreMultipliedBitKHR,
        VkCompositeAlphaFlagsKHR.PostMultipliedBitKHR,
        VkCompositeAlphaFlagsKHR.InheritBitKHR,
    ];
    var compositeAlpha = alphaModes.First(mode => (capabilities.SupportedCompositeAlpha & mode) != 0);

    Span<VkSurfaceFormatKHR> surfaceFormats =
        stackalloc VkSurfaceFormatKHR[physicalDevice.GetSurfaceFormatsKHR_Count(surface)];
    physicalDevice.GetSurfaceFormatsKHR_Write(surface, surfaceFormats);
    var format = surfaceFormats[0].Format;
    var colorSpace = surfaceFormats[0].ColorSpace;

    var swapchain = device.CreateSwapchainKHR(
        new VkSwapchainCreateInfoKHR
        {
            Surface = surface,
            MinImageCount = imageCount,
            ImageFormat = format,
            ImageColorSpace = colorSpace,
            ImageExtent = extent,
            ImageArrayLayers = 1,
            ImageUsage = VkImageUsageFlags.ColorAttachmentBit,
            ImageSharingMode = VkSharingMode.Exclusive,
            PreTransform = capabilities.CurrentTransform,
            CompositeAlpha = compositeAlpha,
            PresentMode = VkPresentModeKHR.FifoKHR,
            Clipped = true,
        },
        null
    );

    var images = new VkImage[device.GetSwapchainImagesKHR_Count(swapchain)];
    device.GetSwapchainImagesKHR_Write(swapchain, images);

    var colorRange = new VkImageSubresourceRange
    {
        AspectMask = VkImageAspectFlags.ColorBit,
        LevelCount = 1,
        LayerCount = 1,
    };
    var imageViews = new VkImageView[images.Length];
    for (var i = 0; i < images.Length; i++)
        imageViews[i] = device.CreateImageView(
            new VkImageViewCreateInfo
            {
                Image = images[i],
                ViewType = VkImageViewType._2D,
                Format = format,
                SubresourceRange = colorRange,
            },
            null
        );

    // Dear ImGui рисуется отдельным совместимым render pass поверх динамического Vulkan-рендера сцены.
    VkAttachmentDescription imguiColorAttachment = new()
    {
        Format = format,
        Samples = VkSampleCountFlags._1Bit,
        LoadOp = VkAttachmentLoadOp.Load,
        StoreOp = VkAttachmentStoreOp.Store,
        StencilLoadOp = VkAttachmentLoadOp.DontCare,
        StencilStoreOp = VkAttachmentStoreOp.DontCare,
        InitialLayout = VkImageLayout.ColorAttachmentOptimal,
        FinalLayout = VkImageLayout.ColorAttachmentOptimal,
    };
    VkAttachmentReference imguiColorReference = new()
    {
        Attachment = 0,
        Layout = VkImageLayout.ColorAttachmentOptimal,
    };
    VkSubpassDescription imguiSubpass = new()
    {
        PipelineBindPoint = VkPipelineBindPoint.Graphics,
        ColorAttachmentCount = 1,
        ColorAttachments = &imguiColorReference,
    };
    VkSubpassDependency imguiDependency = new()
    {
        SrcSubpass = VK.SUBPASS_EXTERNAL,
        DstSubpass = 0,
        SrcStageMask = VkPipelineStageFlags.ColorAttachmentOutputBit,
        DstStageMask = VkPipelineStageFlags.ColorAttachmentOutputBit,
        SrcAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
        DstAccessMask = VkAccessFlags.ColorAttachmentReadBit | VkAccessFlags.ColorAttachmentWriteBit,
        DependencyFlags = VkDependencyFlags.None,
    };
    var imguiRenderPass = device.CreateRenderPass(
        new VkRenderPassCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &imguiColorAttachment,
            SubpassCount = 1,
            Subpasses = &imguiSubpass,
            DependencyCount = 1,
            Dependencies = &imguiDependency,
        },
        null
    );

    var imguiFramebuffers = new VkFramebuffer[imageViews.Length];
    for (int i = 0; i < imageViews.Length; i++)
    {
        VkImageView attachment = imageViews[i];
        imguiFramebuffers[i] = device.CreateFramebuffer(
            new VkFramebufferCreateInfo
            {
                RenderPass = imguiRenderPass,
                AttachmentCount = 1,
                Attachments = &attachment,
                Width = extent.Width,
                Height = extent.Height,
                Layers = 1,
            },
            null
        );
    }

    var imguiContext = ImGui.CreateContext();
    var imguiIo = ImGui.GetIO();
    imguiIo.IniFilename = null;

    // Встроенный шрифт Dear ImGui содержит только базовую латиницу. Подключаем системный TTF со славянскими
    // символами и явно задаём диапазон Latin + Cyrillic до сборки атласа шрифтов.
    uint* imguiGlyphRanges = null;
    var cyrillicFontPath = FindCyrillicFontPath();
    if (cyrillicFontPath is not null)
    {
        imguiGlyphRanges = (uint*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)(3 * sizeof(uint)));
        if (imguiGlyphRanges == null)
            throw new OutOfMemoryException("Could not allocate ImGui glyph ranges.");

        imguiGlyphRanges[0] = 0x0020;
        imguiGlyphRanges[1] = 0x052F;
        imguiGlyphRanges[2] = 0;
        imguiIo.Fonts.AddFontFromFileTTF(
            cyrillicFontPath,
            18f,
            default,
            new ReadOnlySpan<uint>(imguiGlyphRanges, 3)
        );
        Console.WriteLine($"ImGui font: {cyrillicFontPath}");
    }
    else
    {
        imguiIo.Fonts.AddFontDefault();
        Console.Error.WriteLine(
            "Cyrillic font not found. Install DejaVu Sans or Noto Sans; ImGui will use its built-in fallback font."
        );
    }
    var imguiGlfwBackend = new GlfwBackend(window, GlfwBackend.ClientApi.Vulkan);
    var imguiVulkanBackend = new VulkanBackend(
        new VulkanBackend.CreateInfo
        {
            Device = device,
            GraphicsQueue = queue,
            RenderPass = imguiRenderPass,
            SubPass = 0,
            MinImageCount = (int)imageCount,
            // Backend keeps a separate ring of transient ImGui buffers; it is not indexed by swapchain image.
            // Keep at least three frames here so it remains stable when the swapchain image count changes.
            ImageCount = Math.Max(images.Length, 3),
            SampleCount = VkSampleCountFlags._1Bit,
            DescriptorPoolSize = 1000,
        }
    );
    // Создаём отдельное изображение для хранения глубины каждого пикселя.
    var depthFormat = VkFormat.D32SFloat;

    var depthImage = allocator.CreateImage(
        new ImageEx.CreateInfo
        {
            Name = "Starforge Depth Buffer",
            ImageType = VkImageType._2D,
            ImageFormat = depthFormat,
            ImageExtent = new VkExtent3D
            {
                Width = extent.Width,
                Height = extent.Height,
                Depth = 1,
            },
            ImageMipLevels = 1,
            ImageArrayLayers = 1,
            ImageSamples = VkSampleCountFlags._1Bit,
            ImageTiling = VkImageTiling.Optimal,
            ImageUsage = VkImageUsageFlags.DepthStencilAttachmentBit,
            ImageSharingMode = VkSharingMode.Exclusive,
            ImageInitialLayout = VkImageLayout.Undefined,
            AllocPreference = MemoryPreference.PreferGpu,
        }
    );

    // Создаём представление изображения для подключения к рендерингу.
    var depthView = depthImage.CreateImageView(
        VkImageViewType._2D,
        depthImage.GetFullRange(VkImageAspectFlags.DepthBit),
        null
    );

    var depthRange = depthImage.GetFullRange(VkImageAspectFlags.DepthBit);
    // Шейдеры получают позиции и нормали вершин из vertex buffer, а матрицу и цвет объекта из push constants.
    using var compiler = ShaderC.CreateCompiler();
    using var options = ShaderC.CreateCompilerOptions();

    VkShaderModule CompileShader(ReadOnlySpan<byte> glsl, ShaderKind kind)
    {
        using var spirv = compiler.Compile(glsl, kind, "shader"u8, "main"u8, options);
        return ShaderModuleExtensions.FromSpirv(
            device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
            null
        );
    }

    // ShaderStages владеет модулями шейдеров и уничтожает их при Dispose.
    using var shaderStages = new ShaderStages(
        device,
        [
            Presets.ShaderStage.Vertex(
                CompileShader(
                    """
            #version 450

            layout(location = 0) in vec3 position;
            layout(location = 1) in vec3 normal;

            // Push block: mat4 + color + light + inverse model scale (112 bytes).
            layout(push_constant) uniform Push
            {
                mat4 mvp;
                vec4 color;
                vec4 lightTint;
                vec4 normalScale; // xyz: inverse scale for correct non-uniformly scaled face normals
            } pc;

            layout(location = 0) out vec3 vNormal;

            void main()
            {
                gl_Position = pc.mvp * vec4(position, 1.0);
                vNormal = normal * pc.normalScale.xyz;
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
                vec4 normalScale;
            } pc;

            layout(location = 0) in vec3 vNormal;
            layout(location = 0) out vec4 outColor;

            void main()
            {
                // Простое освещение: один направленный свет плюс постоянная «подсветка» от окружения.
                float diffuse = max(dot(normalize(vNormal), normalize(pc.lightTint.xyz)), 0.0);
                vec3 lit = pc.color.rgb * (0.35 + 0.65 * diffuse);
                outColor = vec4(mix(lit, vec3(1.0), pc.lightTint.w), pc.color.a);
            }
            """u8,
                    ShaderKind.FragmentShader
                )
            ),
        ],
        null
    );

    // Создаём графический pipeline с типовыми настройками BRUTAL.
    // VertexInput строит описание атрибутов по полям структуры Vertex.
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
    VkDynamicState* dynamicStates = stackalloc VkDynamicState[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
    var dynamicStateInfo = new VkPipelineDynamicStateCreateInfo
    {
        DynamicStateCount = 2,
        DynamicStates = dynamicStates,
    };
    var pipelineColorFormat = format;
    var rendering = new VkPipelineRenderingCreateInfo
    {
        ColorAttachmentCount = 1,
        ColorAttachmentFormats = &pipelineColorFormat,
        DepthAttachmentFormat = depthFormat,
    };

    // Push constants: быстрый способ передать шейдеру небольшие данные (матрицу и цвет) для каждого объекта.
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
            DynamicState = &dynamicStateInfo,
            RasterizationState = Presets.Rasterization.Fill.CullNone,
            MultisampleState = Presets.Multisample.None,
            ColorBlendState = Presets.BlendState.BlendNone,
            DepthStencilState = Presets.DepthStencil.DepthTestWrite,
            Layout = pipelineLayout,
        },
        null
    );

    // Прозрачный предпросмотр: тест глубины включён, запись глубины отключена,
    // поэтому ghost не меняет глубину уже нарисованного корабля.
    var ghostPipeline = device.CreateGraphicsPipeline(
        VkPipelineCache.NullHandle,
        new VkGraphicsPipelineCreateInfo
        {
            Next = &rendering,
            StageCount = shaderStages.Count,
            Stages = shaderStages,
            VertexInputState = vertexInput,
            InputAssemblyState = Presets.InputAssembly.TriangleList,
            ViewportState = &viewportState,
            DynamicState = &dynamicStateInfo,
            RasterizationState = Presets.Rasterization.Fill.CullNone,
            MultisampleState = Presets.Multisample.None,
            ColorBlendState = Presets.BlendState.BlendColorAlpha,
            DepthStencilState = Presets.DepthStencil.DepthTestNoWrite,
            Layout = pipelineLayout,
        },
        null
    );

    // Создаём команды и синхронизацию; одновременно выполняется один кадр.
    var commandPool = device.CreateCommandPool(
        new VkCommandPoolCreateInfo
        {
            QueueFamilyIndex = queueFamily,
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
        VkImageSubresourceRange subresourceRange
    )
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


    // Пересоздаём все ресурсы, привязанные к размеру swapchain. Render pass остаётся прежним,
    // поскольку формат поверхности не меняется при обычном resize окна.
    void RecreateSwapchain()
    {
        while (window.FramebufferSize.X <= 0 || window.FramebufferSize.Y <= 0)
        {
            Glfw.WaitEvents();
            if (window.ShouldClose)
                return;
        }

        device.WaitIdle();

        var oldSwapchain = swapchain;
        var oldImageViews = imageViews;
        var oldFramebuffers = imguiFramebuffers;
        var oldDepthImage = depthImage;
        var oldDepthView = depthView;
        var oldRenderFinished = renderFinished;

        var newCapabilities = physicalDevice.GetSurfaceCapabilitiesKHR(surface);
        var newExtent = newCapabilities.CurrentExtent;
        if (newExtent.Width == -1 && newExtent.Height == -1)
        {
            newExtent = new VkExtent2D(
                Math.Clamp(window.FramebufferSize.X, newCapabilities.MinImageExtent.Width, newCapabilities.MaxImageExtent.Width),
                Math.Clamp(window.FramebufferSize.Y, newCapabilities.MinImageExtent.Height, newCapabilities.MaxImageExtent.Height)
            );
        }

        var requestedImageCount = Math.Max(newCapabilities.MinImageCount, 2);
        if (newCapabilities.MaxImageCount > 0)
            requestedImageCount = Math.Min(requestedImageCount, newCapabilities.MaxImageCount);

        compositeAlpha = alphaModes.First(mode => (newCapabilities.SupportedCompositeAlpha & mode) != 0);

        var newSwapchain = device.CreateSwapchainKHR(
            new VkSwapchainCreateInfoKHR
            {
                Surface = surface,
                MinImageCount = requestedImageCount,
                ImageFormat = format,
                ImageColorSpace = colorSpace,
                ImageExtent = newExtent,
                ImageArrayLayers = 1,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                PreTransform = newCapabilities.CurrentTransform,
                CompositeAlpha = compositeAlpha,
                PresentMode = VkPresentModeKHR.FifoKHR,
                Clipped = true,
                OldSwapchain = oldSwapchain,
            },
            null
        );

        var newImages = new VkImage[device.GetSwapchainImagesKHR_Count(newSwapchain)];
        device.GetSwapchainImagesKHR_Write(newSwapchain, newImages);

        var newImageViews = new VkImageView[newImages.Length];
        for (var i = 0; i < newImages.Length; i++)
        {
            newImageViews[i] = device.CreateImageView(
                new VkImageViewCreateInfo
                {
                    Image = newImages[i],
                    ViewType = VkImageViewType._2D,
                    Format = format,
                    SubresourceRange = colorRange,
                },
                null
            );
        }

        var newFramebuffers = new VkFramebuffer[newImageViews.Length];
        for (var i = 0; i < newImageViews.Length; i++)
        {
            VkImageView attachment = newImageViews[i];
            newFramebuffers[i] = device.CreateFramebuffer(
                new VkFramebufferCreateInfo
                {
                    RenderPass = imguiRenderPass,
                    AttachmentCount = 1,
                    Attachments = &attachment,
                    Width = newExtent.Width,
                    Height = newExtent.Height,
                    Layers = 1,
                },
                null
            );
        }

        var newDepthImage = allocator.CreateImage(
            new ImageEx.CreateInfo
            {
                Name = "Starforge Depth Buffer",
                ImageType = VkImageType._2D,
                ImageFormat = depthFormat,
                ImageExtent = new VkExtent3D
                {
                    Width = newExtent.Width,
                    Height = newExtent.Height,
                    Depth = 1,
                },
                ImageMipLevels = 1,
                ImageArrayLayers = 1,
                ImageSamples = VkSampleCountFlags._1Bit,
                ImageTiling = VkImageTiling.Optimal,
                ImageUsage = VkImageUsageFlags.DepthStencilAttachmentBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                ImageInitialLayout = VkImageLayout.Undefined,
                AllocPreference = MemoryPreference.PreferGpu,
            }
        );
        var newDepthView = newDepthImage.CreateImageView(
            VkImageViewType._2D,
            newDepthImage.GetFullRange(VkImageAspectFlags.DepthBit),
            null
        );
        var newDepthRange = newDepthImage.GetFullRange(VkImageAspectFlags.DepthBit);
        var newRenderFinished = newImages.Select(_ => device.CreateSemaphore(new VkSemaphoreCreateInfo(), null)).ToArray();

        foreach (var framebuffer in oldFramebuffers)
            device.DestroyFramebuffer(framebuffer, null);
        oldDepthView.Dispose();
        oldDepthImage.Dispose();
        foreach (var semaphore in oldRenderFinished)
            device.DestroySemaphore(semaphore, null);
        foreach (var imageView in oldImageViews)
            device.DestroyImageView(imageView, null);
        device.DestroySwapchainKHR(oldSwapchain, null);

        swapchain = newSwapchain;
        images = newImages;
        imageViews = newImageViews;
        imguiFramebuffers = newFramebuffers;
        depthImage = newDepthImage;
        depthView = newDepthView;
        depthRange = newDepthRange;
        renderFinished = newRenderFinished;
        extent = newExtent;
    }

    var loop = new FixedStepLoop();
    var clock = Stopwatch.StartNew();
    double lastTime = 0;
    var drawList = new List<DrawItem>(4096);
    bool rawMouseMotionSupported = Glfw.RawMotionSupported();

    while (!window.ShouldClose)
    {
        Glfw.PollEvents();

        // Авторизация из меню выполняется в том же процессе и использует уже созданное окно.
        // Сетевое подключение идёт в фоне, чтобы не блокировать цикл отрисовки Vulkan/ImGui.
        if (isLoginMenu
            && interactiveLoginTask is null
            && LoginMenuUi.TryTakeLocalServerRequest(out LocalServerLaunchRequest? localRequest)
            && localRequest is not null)
        {
            try
            {
                localServerProcess.Stop();
                LocalServerProcess serverProcess = localServerProcess.Start(localRequest.ServerPassword);
                ClientLoginRequest localLogin = localRequest.Login;
                interactiveLoginRequest = localLogin;
                interactiveLoginStartsLocalServer = true;
                interactiveLoginAccount = localLogin.AccountName;
                interactiveLoginTask = Task.Run(() =>
                {
                    Exception? lastError = null;
                    for (int attempt = 0; attempt < 40; attempt++)
                    {
                        if (serverProcess.HasExited)
                            throw new InvalidOperationException("Локальный сервер завершился до подключения.");
                        try
                        {
                            return TcpGameClient.ConnectAsync(
                                localLogin.Host, localLogin.Port, content.Hash,
                                playerKeyPath: profileStore.GetPrivateKeyPath(localLogin.ProfileId),
                                userName: localLogin.AccountName, password: localLogin.AccountPassword,
                                registerAccount: localLogin.RegisterAccount,
                                serverAccessPassword: localLogin.ServerAccessPassword).GetAwaiter().GetResult();
                        }
                        catch (System.Net.Sockets.SocketException exception)
                            when (exception.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused)
                        {
                            lastError = exception;
                            Thread.Sleep(500);
                        }
                    }
                    throw new InvalidOperationException("Не удалось подключиться к локальному серверу после 20 секунд ожидания.", lastError);
                });
            }
            catch (Exception exception)
            {
                LoginMenuUi.ReportLoginFailure(exception.Message);
                localServerProcess.Stop();
            }
        }

        if (isLoginMenu
            && interactiveLoginTask is null
            && LoginMenuUi.TryTakeLoginRequest(out ClientLoginRequest? loginRequest)
            && loginRequest is not null)
        {
            interactiveLoginRequest = loginRequest;
            interactiveLoginStartsLocalServer = false;
            interactiveLoginAccount = loginRequest.AccountName;
            interactiveLoginTask = Task.Run(() => TcpGameClient.ConnectAsync(
                loginRequest.Host,
                loginRequest.Port,
                content.Hash,
                playerKeyPath: profileStore.GetPrivateKeyPath(loginRequest.ProfileId),
                userName: loginRequest.AccountName,
                password: loginRequest.AccountPassword,
                registerAccount: loginRequest.RegisterAccount,
                serverAccessPassword: loginRequest.ServerAccessPassword));
        }

        if (interactiveLoginTask is { IsCompleted: true })
        {
            try
            {
                networkClient = interactiveLoginTask.GetAwaiter().GetResult();
                activeConnection.Set(networkClient);
                scene.AttachNetworkClient(networkClient, isLocalServer: localServerProcess.Current is not null);
                isLoginMenu = false;
                LoginMenuUi.ReportLoginSucceeded(
                    interactiveLoginRequest
                        ?? throw new InvalidOperationException("Не удалось восстановить параметры авторизации."),
                    interactiveLoginStartsLocalServer);
                Console.WriteLine($"Авторизация успешна: {interactiveLoginAccount}.");
            }
            catch (Exception exception)
            {
                LoginMenuUi.ReportLoginFailure(exception.Message);
                Console.Error.WriteLine($"Ошибка входа: {exception.Message}");
                localServerProcess.Stop();
            }
            finally
            {
                interactiveLoginTask = null;
                interactiveLoginAccount = null;
                interactiveLoginRequest = null;
                interactiveLoginStartsLocalServer = false;
            }
        }

        if (framebufferResized)
        {
            while ((window.FramebufferSize.X <= 0 || window.FramebufferSize.Y <= 0) && !window.ShouldClose)
                Glfw.WaitEvents();
            if (window.ShouldClose)
                break;

            framebufferResized = false;
            RecreateSwapchain();
            lastTime = clock.Elapsed.TotalSeconds;
            continue;
        }

        imguiGlfwBackend.NewFrame();
        imguiVulkanBackend.NewFrame();
        ImGui.NewFrame();
        ImString.SharedStorage.Reset();

        // Обновляем игру: ввод и камера каждый кадр, симуляция фиксированными шагами.
        var now = clock.Elapsed.TotalSeconds;
        var deltaSeconds = (float)(now - lastTime);
        lastTime = now;
        if (input.ConsumeToggleDeveloperConsole())
            ShipBuilderUi.ToggleDeveloperConsole();

        if (input.ConsumeCancelAction())
        {
            if (isLoginMenu)
                LoginMenuUi.TryCloseTopmostPanel();
            else if (!ShipBuilderUi.TryCloseTopmostPanel(scene))
                scene.CancelCurrentAction();
        }

        bool developerConsoleOpen = ShipBuilderUi.DeveloperConsoleVisible;
        bool uiWantsMouse = isLoginMenu || developerConsoleOpen || ImGui.GetIO().WantCaptureMouse;
        bool uiWantsKeyboard = isLoginMenu || developerConsoleOpen || ImGui.GetIO().WantCaptureKeyboard;
        scene.Update(input, deltaSeconds, extent.Width, extent.Height, uiWantsMouse, uiWantsKeyboard);
        // Builder uses the normal pointer. During flight the cursor is disabled and locked
        // to the viewport centre (FPS mouselook); raw relative motion is enabled below when supported.
        // Reuse uiWantsMouse so the login screen, open panels and ImGui widgets always retain
        // a normal pointer; gameplay captures it only when no UI needs mouse input.
        var desiredCursorMode = CursorModePolicy.ShouldUseNormalCursor(
            isBuilderMode: scene.Mode == ClientGameMode.Builder,
            uiWantsMouse)
            ? Glfw.Constants.GLFW_CURSOR_NORMAL
            : Glfw.Constants.GLFW_CURSOR_DISABLED;

        // Сверяемся с фактическим состоянием GLFW, а не только с локальным кешем.
        // Это повторно захватывает указатель, если оконная система сбросила режим курсора.
        if (window.GetInputMode(GlfwInputMode.Cursor) != desiredCursorMode)
        {
            window.SetInputMode(GlfwInputMode.Cursor, desiredCursorMode);
            input.ResetCursorDelta(ignoreNextCursorPosition: true);
        }

        int desiredRawMouseMotion = desiredCursorMode == Glfw.Constants.GLFW_CURSOR_DISABLED
            && rawMouseMotionSupported
                ? Glfw.Constants.GLFW_TRUE
                : Glfw.Constants.GLFW_FALSE;
        if (window.GetInputMode(GlfwInputMode.RawMouseMotion) != desiredRawMouseMotion)
            window.SetInputMode(GlfwInputMode.RawMouseMotion, desiredRawMouseMotion);
        loop.Advance(deltaSeconds, step => scene.FixedUpdate((float)step));
        scene.BuildDrawList(extent.Width / (float)extent.Height, drawList);
        if (isLoginMenu)
            LoginMenuUi.Draw(extent.Width, extent.Height);
        else
            ShipBuilderUi.Draw(scene, extent.Width, extent.Height);
        ImGui.Render();

        device.WaitForFence(frameFence, -1);
        UpdateAdaptiveGpuMesh(1);
        UpdateAdaptiveGpuMesh(2);
        foreach (BlockShapeKind shapeKind in Enum.GetValues<BlockShapeKind>())
        {
            if (shapeKind != BlockShapeKind.Box)
                UpdateAdaptiveGpuMesh(ConvexBlockMeshBuilder.GetMeshId(shapeKind));
        }

        // При ErrorOutOfDateKHR не сбрасываем fence: submit для такого кадра не состоится.
        int imageIndex;
        try
        {
            var acquireResult = device.AcquireNextImageKHR(
                swapchain,
                -1,
                imageAvailable,
                VkFence.NullHandle,
                out imageIndex
            );
            if (acquireResult == VkResult.SuboptimalKHR)
                framebufferResized = true;
        }
        catch (VkResultError error) when (error.Result == VkResult.ErrorOutOfDateKHR)
        {
            framebufferResized = true;
            continue;
        }

        var image = images[imageIndex];

        commandBuffer.Reset();
        commandBuffer.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);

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

        // Цветное изображение swapchain перед рисованием нужно перевести в раскладку «рисуем в него».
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
        // Каждый кадр очищаем буфер глубины.
        var depthAttachment = new VkRenderingAttachmentInfo
        {
            ImageView = depthView.VkImageView,
            ImageLayout = VkImageLayout.DepthStencilAttachmentOptimal,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.DontCare,
            ClearValue = new VkClearDepthStencilValue
            {
                Depth = 1.0f,
                Stencil = 0,
            },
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
        commandBuffer.SetViewport(
            firstViewport: 0,
            [new VkViewport { Width = extent.Width, Height = extent.Height, MinDepth = 0.0f, MaxDepth = 1.0f }]
        );
        commandBuffer.SetScissor(firstScissor: 0, [new VkRect2D(extent)]);
        commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
        bool ghostPipelineBound = false;
        int boundMeshId = -1;
        foreach (var item in drawList)
        {
            bool isGhost = item.MeshId < 0;
            if (isGhost != ghostPipelineBound)
            {
                commandBuffer.BindPipeline(
                    VkPipelineBindPoint.Graphics,
                    isGhost ? ghostPipeline : pipeline);
                ghostPipelineBound = isGhost;
                boundMeshId = -1;
            }

            int meshId = isGhost ? -item.MeshId - 1 : item.MeshId;
            int drawIndexCount;
            if (meshId == 0)
            {
                if (boundMeshId != 0)
                {
                    commandBuffer.BindVertexBuffers(0, [vertexBuffer], [new ByteSize64(0)]);
                    commandBuffer.BindIndexBuffer(indexBuffer, new ByteSize64(0), VkIndexType.UInt32);
                    boundMeshId = 0;
                }
                drawIndexCount = indexCount;
            }
            else
            {
                if (!adaptiveGpuMeshes.TryGetValue(meshId, out var adaptive)) continue;
                if (boundMeshId != meshId)
                {
                    commandBuffer.BindVertexBuffers(0, [adaptive.VertexBuffer], [new ByteSize64(0)]);
                    commandBuffer.BindIndexBuffer(adaptive.IndexBuffer, new ByteSize64(0), VkIndexType.UInt32);
                    boundMeshId = meshId;
                }
                drawIndexCount = adaptive.IndexCount;
            }
            commandBuffer.PushConstants(pipelineLayout, VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit, new ByteSize(0), item);
            commandBuffer.DrawIndexed(drawIndexCount, 1, 0, 0, 0);
        }

        commandBuffer.EndRendering();

        // UI использует тот же swapchain image и загружаемый цветовой attachment.
        commandBuffer.BeginRenderPass(
            new VkRenderPassBeginInfo
            {
                RenderPass = imguiRenderPass,
                Framebuffer = imguiFramebuffers[imageIndex],
                RenderArea = new VkRect2D(extent),
                ClearValueCount = 0,
                ClearValues = null,
            },
            VkSubpassContents.Inline
        );
        imguiVulkanBackend.RenderDrawData(ImGui.GetDrawData(), commandBuffer);
        commandBuffer.EndRenderPass();

        // Перед показом на экране изображение переводится в раскладку «готово к показу».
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
        device.ResetFences([frameFence]);
        queue.Submit(
            [imageAvailable],
            [VkPipelineStageFlags.ColorAttachmentOutputBit],
            [commandBuffer],
            [signalSemaphore],
            frameFence
        );

        var presentSwapchain = swapchain;
        try
        {
            queue.PresentKHR(
                new VkPresentInfoKHR
                {
                    WaitSemaphoreCount = 1,
                    WaitSemaphores = &signalSemaphore,
                    SwapchainCount = 1,
                    Swapchains = &presentSwapchain,
                    ImageIndices = &imageIndex,
                }
            );
        }
        catch (VkResultError error) when (error.Result == VkResult.ErrorOutOfDateKHR)
        {
            framebufferResized = true;
        }
    }

    // Если окно закрыли во время подключения, освобождаем клиент, когда handshake завершится.
    if (interactiveLoginTask is not null)
    {
        _ = interactiveLoginTask.ContinueWith(
            completed =>
            {
                if (completed.Status == TaskStatus.RanToCompletion)
                    completed.Result.Dispose();
                else if (completed.IsFaulted)
                    _ = completed.Exception;
            },
            TaskScheduler.Default);
    }

    // Сначала закрываем сетевое соединение, чтобы сервер получил штатный disconnect игрока,
    // и только затем просим локальный процесс завершить работу и сохранить состояние.
    activeConnection.Dispose();
    localServerProcess.Stop();

    // Эти дескрипторы не реализуют IDisposable, поэтому уничтожаем их вручную после ожидания GPU и до того, как
    // using-конструкции уничтожат этапы шейдеров, устройство, instance и окно.
    device.WaitIdle();
    imguiVulkanBackend.Dispose();
    imguiGlfwBackend.Dispose();
    ImGui.DestroyContext(imguiContext);
    if (imguiGlyphRanges != null)
        System.Runtime.InteropServices.NativeMemory.Free(imguiGlyphRanges);
    foreach (var framebuffer in imguiFramebuffers)
        device.DestroyFramebuffer(framebuffer, null);
    device.DestroyRenderPass(imguiRenderPass, null);
    // Сначала уничтожаем представление, затем само изображение.
    depthView.Dispose();
    depthImage.Dispose();

    foreach (var adaptive in adaptiveGpuMeshes.Values) { allocator.DestroyBuffer(adaptive.IndexBuffer, adaptive.IndexAllocation); allocator.DestroyBuffer(adaptive.VertexBuffer, adaptive.VertexAllocation); }
    adaptiveGpuMeshes.Clear();
    allocator.DestroyBuffer(indexBuffer, indexAllocation);
    allocator.DestroyBuffer(vertexBuffer, vertexAllocation);
    device.DestroyVmaAllocator(allocator);
    device.DestroyFence(frameFence, null);
    device.DestroySemaphore(imageAvailable, null);
    foreach (var semaphore in renderFinished)
        device.DestroySemaphore(semaphore, null);
    device.DestroyCommandPool(commandPool, null);
    device.DestroyPipeline(ghostPipeline, null);
    device.DestroyPipeline(pipeline, null);
    device.DestroyPipelineLayout(pipelineLayout, null);
    foreach (var imageView in imageViews)
        device.DestroyImageView(imageView, null);
    device.DestroySwapchainKHR(swapchain, null);
    instance.DestroySurfaceKHR(surface, null);
}

static string? FindCyrillicFontPath()
{
    // On Linux use fontconfig first so custom font installations are detected too.
    if (OperatingSystem.IsLinux())
    {
        try
        {
            using var fontconfig = Process.Start(
                new ProcessStartInfo
                {
                    FileName = "fc-match",
                    ArgumentList = { "-f", "%{file}", "DejaVu Sans" },
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }
            );
            if (fontconfig is not null && fontconfig.WaitForExit(2000))
            {
                var detectedPath = fontconfig.StandardOutput.ReadToEnd().Trim();
                if (File.Exists(detectedPath))
                    return detectedPath;
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // fontconfig is optional; try common installation paths below.
        }
    }

    var candidates = new[]
    {
        // Fedora / Bazzite (DejaVu and Noto font packages).
        "/usr/share/fonts/dejavu-sans-fonts/DejaVuSans.ttf",
        "/usr/share/fonts/dejavu/DejaVuSans.ttf",
        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        "/usr/share/fonts/google-noto/NotoSans-Regular.ttf",
        "/usr/share/fonts/noto/NotoSans-Regular.ttf",
        "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf",
        "/usr/share/fonts/opentype/noto/NotoSans-Regular.ttf",
        // Windows.
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "segoeui.ttf"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf"),
        // macOS.
        "/System/Library/Fonts/Supplemental/Arial.ttf",
        "/System/Library/Fonts/Supplemental/Arial Unicode.ttf",
    };

    return candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
}

struct Vertex(float3 position, float3 normal)
{
    public float3 Position = position;
    public float3 Normal = normal;
}


/// <summary>Освобождает сетевой клиент, даже если он был создан уже после старта окна.</summary>
sealed class ClientConnectionLifetime(TcpGameClient? initialClient) : IDisposable
{
    private TcpGameClient? _client = initialClient;

    public void Set(TcpGameClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (_client is not null)
            throw new InvalidOperationException("Сетевое подключение уже установлено.");
        _client = client;
    }

    public void Dispose() => Interlocked.Exchange(ref _client, null)?.Dispose();
}
