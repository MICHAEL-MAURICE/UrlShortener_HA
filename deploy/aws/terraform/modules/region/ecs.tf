locals {
  common_env = {
    DOTNET_ENVIRONMENT           = "Production"
    Region__Name                 = var.region
    Region__LeaseProvider        = "Route53Arc"
    Region__Arc__RoutingControlArn = var.arc_routing_control_arn
    IdAllocation__RegionSlot     = tostring(var.region_slot)
    DynamoDb__AwsRegion          = var.region
    DynamoDb__TableName          = var.dynamodb_table_name
    DynamoDb__TimeoutMs          = "150"
    Redis__ConnectionString      = "${aws_elasticache_replication_group.this.configuration_endpoint_address}:6379,ssl=true,abortConnect=false"
    Kafka__BootstrapServers      = aws_msk_cluster.this.bootstrap_brokers_sasl_scram
    Kafka__SecurityProtocol      = "SaslSsl"
    Kafka__SaslMechanism         = "ScramSha512"
    Kafka__KeySpread             = "1"    # short-code keys: no cross-worker row-lock contention (ADR-0009); raise if one partition's lag alarms
    Kafka__BatchSize             = "5000"
    Kafka__BatchWindowMs         = "1000"
    Links__PublicBaseUrl         = var.public_base_url
    Cache__EdgeMaxTtl            = format("%02d:%02d:%02d", floor(var.edge_max_ttl_seconds / 3600), floor(var.edge_max_ttl_seconds % 3600 / 60), var.edge_max_ttl_seconds % 60)
    Edge__Mode                   = "CloudFront"
    Edge__CloudFrontDistributionId = var.cloudfront_distribution
    Network__TrustedProxies__0   = var.vpc_cidr # the ALB; it appends the CloudFront-supplied client IP
    Network__ForwardLimit        = "2"
    Telemetry__TraceSampleRatio  = "0.01"
    OTEL_EXPORTER_OTLP_ENDPOINT  = "http://localhost:4317"
  }
  arc_env = { for i, e in var.arc_cluster_endpoints : "Region__Arc__ClusterEndpoints__${i}" => e }
  common_secrets = [
    { name = "Edge__OriginSecret", valueFrom = var.edge_secret_arn },
    { name = "Analytics__VisitorHashKey", valueFrom = var.visitor_hash_secret_arn },
    { name = "Kafka__SaslUsername", valueFrom = "${aws_secretsmanager_secret.msk_scram.arn}:username::" },
    { name = "Kafka__SaslPassword", valueFrom = "${aws_secretsmanager_secret.msk_scram.arn}:password::" },
    { name = "Postgres__ConnectionString", valueFrom = aws_secretsmanager_secret.pg_connection.arn },
  ]
  services = {
    redirect = { image = var.images.redirect, cpu = 2048, memory = 4096, capacity = var.redirect_capacity, port = true }
    api      = { image = var.images.api, cpu = 1024, memory = 2048, capacity = var.api_capacity, port = true }
    worker   = { image = var.images.worker, cpu = 1024, memory = 2048, capacity = var.worker_capacity, port = false }
  }
}

# Connection string assembled by the deploy pipeline from the RDS-managed master secret (or an app-scoped user).
resource "aws_secretsmanager_secret" "pg_connection" {
  name = "${var.name}/${var.region}/postgres-connection"
}

resource "aws_ecs_cluster" "this" {
  name = "${var.name}-${var.region}"
  setting {
    name  = "containerInsights"
    value = "enhanced"
  }
}

resource "aws_cloudwatch_log_group" "app" {
  for_each          = local.services
  name              = "/ecs/${var.name}/${each.key}"
  retention_in_days = 30
}

data "aws_iam_policy_document" "ecs_assume" {
  statement {
    actions = ["sts:AssumeRole"]
    principals {
      type        = "Service"
      identifiers = ["ecs-tasks.amazonaws.com"]
    }
  }
}

resource "aws_iam_role" "execution" {
  name               = "${var.name}-${var.region}-ecs-execution"
  assume_role_policy = data.aws_iam_policy_document.ecs_assume.json
}

resource "aws_iam_role_policy_attachment" "execution" {
  role       = aws_iam_role.execution.name
  policy_arn = "arn:aws:iam::aws:policy/service-role/AmazonECSTaskExecutionRolePolicy"
}

resource "aws_iam_role_policy" "execution_secrets" {
  role = aws_iam_role.execution.id
  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      { Effect = "Allow", Action = ["secretsmanager:GetSecretValue"], Resource = [var.edge_secret_arn, var.visitor_hash_secret_arn, aws_secretsmanager_secret.msk_scram.arn, aws_secretsmanager_secret.pg_connection.arn] },
      { Effect = "Allow", Action = ["kms:Decrypt"], Resource = [aws_kms_key.msk.arn] },
    ]
  })
}

resource "aws_iam_role" "task" {
  name               = "${var.name}-${var.region}-ecs-task"
  assume_role_policy = data.aws_iam_policy_document.ecs_assume.json
}

# Least privilege for the application itself (separate from the execution role).
resource "aws_iam_role_policy" "task" {
  role = aws_iam_role.task.id
  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      { Effect = "Allow", Action = ["dynamodb:GetItem", "dynamodb:PutItem", "dynamodb:UpdateItem", "dynamodb:DescribeTable"], Resource = var.dynamodb_table_arn },
      { Effect = "Allow", Action = ["route53-recovery-cluster:GetRoutingControlState"], Resource = var.arc_routing_control_arn },
      { Effect = "Allow", Action = ["cloudfront:CreateInvalidation"], Resource = "arn:aws:cloudfront::*:distribution/${var.cloudfront_distribution}" },
      { Effect = "Allow", Action = ["cloudwatch:PutMetricData", "xray:PutTraceSegments", "xray:PutTelemetryRecords", "logs:PutLogEvents", "logs:CreateLogStream"], Resource = "*" },
    ]
  })
}

resource "aws_ecs_task_definition" "app" {
  for_each                 = local.services
  family                   = "${var.name}-${each.key}"
  requires_compatibilities = ["FARGATE"]
  network_mode             = "awsvpc"
  cpu                      = each.value.cpu
  memory                   = each.value.memory
  execution_role_arn       = aws_iam_role.execution.arn
  task_role_arn            = aws_iam_role.task.arn
  runtime_platform {
    operating_system_family = "LINUX"
    cpu_architecture        = "ARM64" # Graviton: Dockerfile builds per TARGETARCH
  }
  container_definitions = jsonencode([
    {
      name         = each.key
      image        = each.value.image
      essential    = true
      portMappings = [{ containerPort = 8080, protocol = "tcp" }]
      environment  = [for k, v in merge(local.common_env, local.arc_env, each.key == "worker" ? { Kafka__SubscribePattern = "^([a-z0-9-]+\\.)?click-events$", Maintenance__Interval = "01:00:00", StreamInvalidator__Enabled = "true", Kafka__ConsumerEnabled = tostring(var.is_primary) } : {}) : { name = k, value = v }]
      secrets      = local.common_secrets
      healthCheck  = { command = ["CMD", "dotnet", "app.dll", "--probe"], interval = 10, timeout = 5, retries = 3, startPeriod = 20 }
      stopTimeout  = 30
      logConfiguration = {
        logDriver = "awslogs"
        options   = { awslogs-group = aws_cloudwatch_log_group.app[each.key].name, awslogs-region = var.region, awslogs-stream-prefix = each.key }
      }
    },
    {
      # ADOT collector sidecar: OTLP in, CloudWatch metrics (EMF) + X-Ray traces out.
      name      = "otel-collector"
      image     = "public.ecr.aws/aws-observability/aws-otel-collector:v0.43.3"
      essential = false
      command   = ["--config=/etc/ecs/ecs-cloudwatch-xray.yaml"]
      logConfiguration = {
        logDriver = "awslogs"
        options   = { awslogs-group = aws_cloudwatch_log_group.app[each.key].name, awslogs-region = var.region, awslogs-stream-prefix = "otel" }
      }
    },
  ])
}

# ---------------------------------------------------------------- ALB
resource "aws_lb" "this" {
  name                       = substr("${var.name}-${var.region}", 0, 32)
  load_balancer_type         = "application"
  subnets                    = aws_subnet.public[*].id
  security_groups            = [aws_security_group.alb.id]
  idle_timeout               = 60
  drop_invalid_header_fields = true
}

resource "aws_lb_target_group" "app" {
  for_each             = { for k, v in local.services : k => v if v.port }
  name                 = substr("${var.name}-${each.key}", 0, 32)
  port                 = 8080
  protocol             = "HTTP"
  target_type          = "ip"
  vpc_id               = aws_vpc.this.id
  deregistration_delay = 15
  health_check {
    path                = "/healthz/ready"
    healthy_threshold   = 2
    unhealthy_threshold = 2
    interval            = 10
    timeout             = 5
  }
}

data "aws_secretsmanager_secret_version" "edge" { secret_id = var.edge_secret_arn }

resource "aws_lb_listener" "https" {
  load_balancer_arn = aws_lb.this.arn
  port              = 443
  protocol          = "HTTPS"
  ssl_policy        = "ELBSecurityPolicy-TLS13-1-2-2021-06"
  certificate_arn   = var.certificate_arn
  default_action {
    type = "fixed-response"
    fixed_response {
      content_type = "text/plain"
      message_body = "forbidden"
      status_code  = "403" # anything without the CloudFront secret header
    }
  }
}

resource "aws_lb_listener_rule" "api" {
  listener_arn = aws_lb_listener.https.arn
  priority     = 10
  action {
    type             = "forward"
    target_group_arn = aws_lb_target_group.app["api"].arn
  }
  condition {
    path_pattern { values = ["/api/*", "/openapi/*"] }
  }
  condition {
    http_header {
      http_header_name = "X-Edge-Auth"
      values           = [data.aws_secretsmanager_secret_version.edge.secret_string]
    }
  }
}

resource "aws_lb_listener_rule" "redirect" {
  listener_arn = aws_lb_listener.https.arn
  priority     = 20
  action {
    type             = "forward"
    target_group_arn = aws_lb_target_group.app["redirect"].arn
  }
  condition {
    http_header {
      http_header_name = "X-Edge-Auth"
      values           = [data.aws_secretsmanager_secret_version.edge.secret_string]
    }
  }
}

# Route 53 health checks call /healthz/ready directly (no secret); allow only that path.
resource "aws_lb_listener_rule" "health" {
  listener_arn = aws_lb_listener.https.arn
  priority     = 5
  action {
    type             = "forward"
    target_group_arn = aws_lb_target_group.app["redirect"].arn
  }
  condition {
    path_pattern { values = ["/healthz/ready"] }
  }
}

# ---------------------------------------------------------------- services + autoscaling
resource "aws_ecs_service" "app" {
  for_each                           = local.services
  name                               = each.key
  cluster                            = aws_ecs_cluster.this.id
  task_definition                    = aws_ecs_task_definition.app[each.key].arn
  desired_count                      = each.value.capacity.min
  launch_type                        = "FARGATE"
  deployment_minimum_healthy_percent = 100
  deployment_maximum_percent         = 200
  health_check_grace_period_seconds  = each.value.port ? 30 : null
  deployment_circuit_breaker {
    enable   = true
    rollback = true
  }
  network_configuration {
    subnets         = aws_subnet.private[*].id
    security_groups = [aws_security_group.app.id]
  }
  dynamic "load_balancer" {
    for_each = each.value.port ? [1] : []
    content {
      target_group_arn = aws_lb_target_group.app[each.key].arn
      container_name   = each.key
      container_port   = 8080
    }
  }
  lifecycle { ignore_changes = [desired_count] }
}

resource "aws_appautoscaling_target" "app" {
  for_each           = local.services
  service_namespace  = "ecs"
  resource_id        = "service/${aws_ecs_cluster.this.name}/${aws_ecs_service.app[each.key].name}"
  scalable_dimension = "ecs:service:DesiredCount"
  min_capacity       = each.value.capacity.min
  max_capacity       = each.value.capacity.max
}

resource "aws_appautoscaling_policy" "cpu" {
  for_each           = { for k, v in local.services : k => v if k != "worker" }
  name               = "${each.key}-cpu"
  policy_type        = "TargetTrackingScaling"
  service_namespace  = "ecs"
  resource_id        = aws_appautoscaling_target.app[each.key].resource_id
  scalable_dimension = aws_appautoscaling_target.app[each.key].scalable_dimension
  target_tracking_scaling_policy_configuration {
    target_value       = 50 # headroom for a 2x spike while new tasks start (~60-90 s)
    scale_in_cooldown  = 300
    scale_out_cooldown = 30
    predefined_metric_specification { predefined_metric_type = "ECSServiceAverageCPUUtilization" }
  }
}

resource "aws_appautoscaling_policy" "redirect_requests" {
  name               = "redirect-requests"
  policy_type        = "TargetTrackingScaling"
  service_namespace  = "ecs"
  resource_id        = aws_appautoscaling_target.app["redirect"].resource_id
  scalable_dimension = aws_appautoscaling_target.app["redirect"].scalable_dimension
  target_tracking_scaling_policy_configuration {
    target_value       = 120000 # requests per target per minute (~2,000 rps per 2-vCPU task; measured locally ~10k rps/replica on 4 shared vCPUs)
    scale_out_cooldown = 30
    scale_in_cooldown  = 300
    predefined_metric_specification {
      predefined_metric_type = "ALBRequestCountPerTarget"
      resource_label         = "${aws_lb.this.arn_suffix}/${aws_lb_target_group.app["redirect"].arn_suffix}"
    }
  }
}

# Analytics workers scale on consumer lag (published by the app via OTel → CloudWatch). Measured (ADR-0009): workers
# stop adding throughput once the reporting store saturates (1→4 workers +18 %, 8 workers −20 % on one PostgreSQL),
# so worker max_capacity must be sized together with the number of reporting-store shards, not independently.
resource "aws_appautoscaling_policy" "worker_lag" {
  name               = "worker-lag"
  policy_type        = "TargetTrackingScaling"
  service_namespace  = "ecs"
  resource_id        = aws_appautoscaling_target.app["worker"].resource_id
  scalable_dimension = aws_appautoscaling_target.app["worker"].scalable_dimension
  target_tracking_scaling_policy_configuration {
    target_value       = 50000 # messages of lag per worker
    scale_out_cooldown = 60
    scale_in_cooldown  = 600
    customized_metric_specification {
      metric_name = "urlshortener.analytics.consumer_lag"
      namespace   = "UrlShortener"
      statistic   = "Maximum"
    }
  }
}

# ---------------------------------------------------------------- regional alarms
resource "aws_cloudwatch_metric_alarm" "redirect_latency_p99" {
  alarm_name          = "${var.name}-${var.region}-redirect-p99"
  alarm_description   = "Origin p99 > 100 ms for 10 minutes"
  namespace           = "AWS/ApplicationELB"
  metric_name         = "TargetResponseTime"
  dimensions          = { LoadBalancer = aws_lb.this.arn_suffix, TargetGroup = aws_lb_target_group.app["redirect"].arn_suffix }
  extended_statistic  = "p99"
  period              = 60
  evaluation_periods  = 10
  threshold           = 0.1
  comparison_operator = "GreaterThanThreshold"
  alarm_actions       = var.alarm_sns_topic_arn == null ? [] : [var.alarm_sns_topic_arn]
}

resource "aws_cloudwatch_metric_alarm" "origin_5xx" {
  alarm_name          = "${var.name}-${var.region}-origin-5xx"
  alarm_description   = "Redirect target 5xx > 50/min (503s mean no authoritative answer was possible)"
  namespace           = "AWS/ApplicationELB"
  metric_name         = "HTTPCode_Target_5XX_Count"
  dimensions          = { LoadBalancer = aws_lb.this.arn_suffix, TargetGroup = aws_lb_target_group.app["redirect"].arn_suffix }
  statistic           = "Sum"
  period              = 60
  evaluation_periods  = 3
  threshold           = 50
  comparison_operator = "GreaterThanThreshold"
  alarm_actions       = var.alarm_sns_topic_arn == null ? [] : [var.alarm_sns_topic_arn]
}
