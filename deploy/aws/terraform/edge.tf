# ---------------------------------------------------------------- CloudFront edge
# Contract (docs/caching.md):
#  * The origin returns "public, max-age=0, s-maxage=min(EdgeMaxTtl, remaining lifetime)" only to the trusted edge,
#    so CloudFront can never serve a 302 past the link's expiry and at most EdgeMaxTtl past a disable.
#  * A viewer-response CloudFront Function rewrites Cache-Control to "private, no-store" for every 3xx, so browsers
#    never reuse a tracked redirect: every repeat visit reaches CloudFront, whose real-time log records the click
#    (cache hit or miss). The origin does not record clicks for edge traffic (count-once rule).
resource "aws_cloudfront_function" "viewer_response" {
  provider = aws.global
  name     = "${local.prefix}-viewer-response"
  runtime  = "cloudfront-js-2.0"
  publish  = true
  code     = file("${path.module}/../edge/viewer-response.js")
}

resource "aws_cloudfront_cache_policy" "redirects" {
  provider    = aws.global
  name        = "${local.prefix}-redirects"
  comment     = "Cache 302s by exact (case-sensitive) path only; lifetime from origin s-maxage, capped"
  min_ttl     = 0
  default_ttl = 0 # no s-maxage from origin (404/503/direct) => not cached
  max_ttl     = var.edge_max_ttl_seconds

  parameters_in_cache_key_and_forwarded_to_origin {
    cookies_config { cookie_behavior = "none" }
    headers_config { header_behavior = "none" }
    query_strings_config { query_string_behavior = "none" }
    enable_accept_encoding_gzip   = false
    enable_accept_encoding_brotli = false
  }
}

resource "aws_cloudfront_origin_request_policy" "redirects" {
  provider = aws.global
  name     = "${local.prefix}-redirects"
  comment  = "Forward only what the origin needs for direct-traffic analytics; not part of the cache key"
  cookies_config { cookie_behavior = "none" }
  query_strings_config { query_string_behavior = "none" }
  headers_config {
    header_behavior = "whitelist"
    headers { items = ["User-Agent", "Referer", "CloudFront-Viewer-Country"] }
  }
}

data "aws_cloudfront_cache_policy" "caching_disabled" {
  provider = aws.global
  name     = "Managed-CachingDisabled"
}

data "aws_cloudfront_origin_request_policy" "all_viewer_except_host" {
  provider = aws.global
  name     = "Managed-AllViewerExceptHostHeader"
}

resource "aws_cloudfront_distribution" "edge" {
  provider        = aws.global
  enabled         = true
  is_ipv6_enabled = true
  http_version    = "http2and3"
  price_class     = "PriceClass_All"
  aliases         = [var.domain_name]
  web_acl_id      = aws_wafv2_web_acl.edge.arn
  comment         = "${local.prefix} short links"

  # Redirect reads: latency-routed to the nearest healthy region (Route 53 latency records + health checks).
  origin {
    origin_id   = "redirect"
    domain_name = "origin.${var.domain_name}"
    custom_origin_config {
      http_port                = 80
      https_port               = 443
      origin_protocol_policy   = "https-only"
      origin_ssl_protocols     = ["TLSv1.2"]
      origin_read_timeout      = 5
      origin_keepalive_timeout = 60
    }
    custom_header {
      name  = "X-Edge-Auth"
      value = random_password.edge_origin_secret.result
    }
    origin_shield {
      enabled              = true # one more collapse layer in front of the regions during viral spikes
      origin_shield_region = var.primary_region
    }
  }

  # API (writes, stats, admin): always the write-primary region, selected by ARC-controlled failover records.
  origin {
    origin_id   = "api"
    domain_name = "write-origin.${var.domain_name}"
    custom_origin_config {
      http_port              = 80
      https_port             = 443
      origin_protocol_policy = "https-only"
      origin_ssl_protocols   = ["TLSv1.2"]
    }
    custom_header {
      name  = "X-Edge-Auth"
      value = random_password.edge_origin_secret.result
    }
  }

  default_cache_behavior {
    target_origin_id         = "redirect"
    viewer_protocol_policy   = "redirect-to-https"
    allowed_methods          = ["GET", "HEAD"]
    cached_methods           = ["GET", "HEAD"]
    compress                 = false
    cache_policy_id          = aws_cloudfront_cache_policy.redirects.id
    origin_request_policy_id = aws_cloudfront_origin_request_policy.redirects.id
    realtime_log_config_arn  = aws_cloudfront_realtime_log_config.clicks.arn

    function_association {
      event_type   = "viewer-response"
      function_arn = aws_cloudfront_function.viewer_response.arn
    }
  }

  ordered_cache_behavior {
    path_pattern             = "/api/*"
    target_origin_id         = "api"
    viewer_protocol_policy   = "https-only"
    allowed_methods          = ["GET", "HEAD", "OPTIONS", "PUT", "POST", "PATCH", "DELETE"]
    cached_methods           = ["GET", "HEAD"]
    cache_policy_id          = data.aws_cloudfront_cache_policy.caching_disabled.id
    origin_request_policy_id = data.aws_cloudfront_origin_request_policy.all_viewer_except_host.id
  }

  custom_error_response {
    error_code            = 404
    error_caching_min_ttl = 0 # no negative caching at the edge (read-after-create for aliases)
  }

  custom_error_response {
    error_code            = 503
    error_caching_min_ttl = 0
  }

  restrictions {
    geo_restriction { restriction_type = "none" }
  }

  viewer_certificate {
    acm_certificate_arn      = var.cloudfront_certificate_arn
    ssl_support_method       = "sni-only"
    minimum_protocol_version = "TLSv1.2_2021"
  }
}

# ---------------------------------------------------------------- real-time logs => Kinesis => bridge => MSK
resource "aws_kinesis_stream" "edge_clicks" {
  provider         = aws.primary
  name             = "${local.prefix}-edge-clicks"
  retention_period = 24
  encryption_type  = "KMS"
  kms_key_id       = "alias/aws/kinesis"
  stream_mode_details { stream_mode = "ON_DEMAND" }
}

resource "aws_iam_role" "realtime_logs" {
  provider = aws.global
  name     = "${local.prefix}-cf-realtime-logs"
  assume_role_policy = jsonencode({
    Version   = "2012-10-17"
    Statement = [{ Effect = "Allow", Principal = { Service = "cloudfront.amazonaws.com" }, Action = "sts:AssumeRole" }]
  })
}

resource "aws_iam_role_policy" "realtime_logs" {
  provider = aws.global
  role     = aws_iam_role.realtime_logs.id
  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect   = "Allow"
      Action   = ["kinesis:DescribeStreamSummary", "kinesis:DescribeStream", "kinesis:PutRecord", "kinesis:PutRecords"]
      Resource = aws_kinesis_stream.edge_clicks.arn
    }]
  })
}

resource "aws_cloudfront_realtime_log_config" "clicks" {
  provider      = aws.global
  name          = "${local.prefix}-clicks"
  sampling_rate = 100 # every request; analytics correctness depends on it
  fields = ["timestamp", "c-ip", "cs-method", "cs-uri-stem", "sc-status", "x-edge-request-id", "x-edge-result-type",
  "cs-user-agent", "cs-referer", "c-country"]

  endpoint {
    stream_type = "Kinesis"
    kinesis_stream_config {
      role_arn   = aws_iam_role.realtime_logs.arn
      stream_arn = aws_kinesis_stream.edge_clicks.arn
    }
  }
}

data "archive_file" "bridge" {
  type        = "zip"
  source_dir  = "${path.module}/../edge-log-bridge/build" # see edge-log-bridge/README: pip install -r requirements.txt -t build && cp handler.py build/
  output_path = "${path.module}/.build/edge-log-bridge.zip"
}

resource "aws_iam_role" "bridge" {
  provider = aws.primary
  name     = "${local.prefix}-edge-log-bridge"
  assume_role_policy = jsonencode({
    Version   = "2012-10-17"
    Statement = [{ Effect = "Allow", Principal = { Service = "lambda.amazonaws.com" }, Action = "sts:AssumeRole" }]
  })
}

resource "aws_iam_role_policy_attachment" "bridge_kinesis" {
  provider   = aws.primary
  role       = aws_iam_role.bridge.name
  policy_arn = "arn:aws:iam::aws:policy/service-role/AWSLambdaKinesisExecutionRole"
}

resource "aws_iam_role_policy_attachment" "bridge_vpc" {
  provider   = aws.primary
  role       = aws_iam_role.bridge.name
  policy_arn = "arn:aws:iam::aws:policy/service-role/AWSLambdaVPCAccessExecutionRole"
}

resource "aws_iam_role_policy" "bridge_secrets" {
  provider = aws.primary
  role     = aws_iam_role.bridge.id
  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      { Effect = "Allow", Action = ["secretsmanager:GetSecretValue"], Resource = [aws_secretsmanager_secret.visitor_hash_key.arn, module.primary.msk_scram_secret_arn] },
      { Effect = "Allow", Action = ["sqs:SendMessage"], Resource = aws_sqs_queue.bridge_dlq.arn },
    ]
  })
}

resource "aws_sqs_queue" "bridge_dlq" {
  provider                  = aws.primary
  name                      = "${local.prefix}-edge-log-bridge-dlq"
  message_retention_seconds = 1209600
}

resource "aws_lambda_function" "bridge" {
  provider         = aws.primary
  function_name    = "${local.prefix}-edge-log-bridge"
  role             = aws_iam_role.bridge.arn
  runtime          = "python3.12"
  handler          = "handler.handle"
  architectures    = ["arm64"]
  filename         = data.archive_file.bridge.output_path
  source_code_hash = data.archive_file.bridge.output_base64sha256
  timeout          = 60
  memory_size      = 512

  vpc_config {
    subnet_ids         = module.primary.private_subnet_ids
    security_group_ids = [module.primary.app_security_group_id]
  }

  environment {
    variables = {
      KAFKA_BOOTSTRAP         = module.primary.msk_bootstrap_brokers
      KAFKA_TOPIC             = "click-events"
      KAFKA_SECRET_ARN        = module.primary.msk_scram_secret_arn
      VISITOR_HASH_SECRET_ARN = aws_secretsmanager_secret.visitor_hash_key.arn
    }
  }
}

resource "aws_lambda_event_source_mapping" "bridge" {
  provider                           = aws.primary
  event_source_arn                   = aws_kinesis_stream.edge_clicks.arn
  function_name                      = aws_lambda_function.bridge.arn
  starting_position                  = "LATEST"
  batch_size                         = 1000
  maximum_batching_window_in_seconds = 1
  parallelization_factor             = 4
  bisect_batch_on_function_error     = true
  maximum_retry_attempts             = 10
  function_response_types            = ["ReportBatchItemFailures"]
  destination_config {
    on_failure { destination_arn = aws_sqs_queue.bridge_dlq.arn }
  }
}

# ---------------------------------------------------------------- WAF (edge DDoS / bot controls)
# Shield Standard is automatic on CloudFront. These rules add L7 protection; app-level quotas (10/100/10,000 per hour)
# are enforced by the distributed limiter behind it.
resource "aws_wafv2_web_acl" "edge" {
  provider = aws.global
  name     = "${local.prefix}-edge"
  scope    = "CLOUDFRONT"

  default_action {
    allow {}
  }

  rule {
    name     = "ip-reputation"
    priority = 1
    override_action {
      none {}
    }
    statement {
      managed_rule_group_statement {
        vendor_name = "AWS"
        name        = "AWSManagedRulesAmazonIpReputationList"
      }
    }
    visibility_config {
      cloudwatch_metrics_enabled = true
      metric_name                = "ip-reputation"
      sampled_requests_enabled   = true
    }
  }

  rule {
    name     = "common"
    priority = 2
    override_action {
      none {}
    }
    statement {
      managed_rule_group_statement {
        vendor_name = "AWS"
        name        = "AWSManagedRulesCommonRuleSet"
      }
    }
    visibility_config {
      cloudwatch_metrics_enabled = true
      metric_name                = "common"
      sampled_requests_enabled   = true
    }
  }

  # Per-IP flood ceiling across all paths (redirects included).
  rule {
    name     = "rate-all"
    priority = 10
    action {
      block {}
    }
    statement {
      rate_based_statement {
        limit                 = 6000 # requests per 5 minutes per IP
        aggregate_key_type    = "IP"
        evaluation_window_sec = 300
      }
    }
    visibility_config {
      cloudwatch_metrics_enabled = true
      metric_name                = "rate-all"
      sampled_requests_enabled   = true
    }
  }

  # Edge backstop for link creation (the app limiter is authoritative and plan-aware).
  rule {
    name     = "rate-create"
    priority = 11
    action {
      block {}
    }
    statement {
      rate_based_statement {
        limit                 = 300
        aggregate_key_type    = "IP"
        evaluation_window_sec = 300
        scope_down_statement {
          byte_match_statement {
            search_string         = "/api/v1/shorten"
            positional_constraint = "STARTS_WITH"
            field_to_match {
              uri_path {}
            }
            text_transformation {
              priority = 0
              type     = "NONE"
            }
          }
        }
      }
    }
    visibility_config {
      cloudwatch_metrics_enabled = true
      metric_name                = "rate-create"
      sampled_requests_enabled   = true
    }
  }

  # Bot Control applied to the API only (redirect traffic from link-preview bots is legitimate and is classified, not blocked).
  rule {
    name     = "bot-control-api"
    priority = 20
    override_action {
      none {}
    }
    statement {
      managed_rule_group_statement {
        vendor_name = "AWS"
        name        = "AWSManagedRulesBotControlRuleSet"
        managed_rule_group_configs {
          aws_managed_rules_bot_control_rule_set { inspection_level = "COMMON" }
        }
        scope_down_statement {
          byte_match_statement {
            search_string         = "/api/"
            positional_constraint = "STARTS_WITH"
            field_to_match {
              uri_path {}
            }
            text_transformation {
              priority = 0
              type     = "NONE"
            }
          }
        }
      }
    }
    visibility_config {
      cloudwatch_metrics_enabled = true
      metric_name                = "bot-control-api"
      sampled_requests_enabled   = true
    }
  }

  visibility_config {
    cloudwatch_metrics_enabled = true
    metric_name                = "${local.prefix}-edge"
    sampled_requests_enabled   = true
  }
}
