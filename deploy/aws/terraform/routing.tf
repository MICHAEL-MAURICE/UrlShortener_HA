# ---------------------------------------------------------------- Route 53 Application Recovery Controller
# The write-primary authority. Exactly one routing control should be ON. Hosts read it through the 5-region ARC
# cluster data plane (Region:LeaseProvider=Route53Arc) and fail closed when they cannot.
resource "aws_route53recoverycontrolconfig_cluster" "arc" {
  provider = aws.global
  name     = "${local.prefix}-arc"
}

resource "aws_route53recoverycontrolconfig_control_panel" "writes" {
  provider    = aws.global
  name        = "${local.prefix}-write-primary"
  cluster_arn = aws_route53recoverycontrolconfig_cluster.arc.arn
}

resource "aws_route53recoverycontrolconfig_routing_control" "write_primary" {
  provider          = aws.global
  for_each          = toset(local.region_names)
  name              = "write-primary-${each.key}"
  cluster_arn       = aws_route53recoverycontrolconfig_cluster.arc.arn
  control_panel_arn = aws_route53recoverycontrolconfig_control_panel.writes.arn
}

# Never allow zero write regions by accident (a deliberate full write freeze is done by scaling the API down).
resource "aws_route53recoverycontrolconfig_safety_rule" "at_least_one" {
  provider          = aws.global
  name              = "at-least-one-writer"
  control_panel_arn = aws_route53recoverycontrolconfig_control_panel.writes.arn
  wait_period_ms    = 5000
  asserted_controls = [for rc in aws_route53recoverycontrolconfig_routing_control.write_primary : rc.arn]
  rule_config {
    inverted  = false
    threshold = 1
    type      = "ATLEAST"
  }
}

resource "aws_route53_health_check" "write_primary" {
  provider            = aws.global
  for_each            = aws_route53recoverycontrolconfig_routing_control.write_primary
  type                = "RECOVERY_CONTROL"
  routing_control_arn = each.value.arn
}

# ---------------------------------------------------------------- DNS
# origin.<domain>: latency-based, health-checked => CloudFront reaches the nearest healthy region for redirects.
resource "aws_route53_health_check" "origin" {
  provider          = aws.global
  for_each          = { for k, m in local.regions : k => m.alb_dns_name }
  type              = "HTTPS"
  fqdn              = each.value
  resource_path     = "/healthz/ready"
  port              = 443
  request_interval  = 10
  failure_threshold = 3
  regions           = ["us-east-1", "us-west-2", "eu-west-1"]
}

resource "aws_route53_record" "origin" {
  provider        = aws.global
  for_each        = local.regions
  zone_id         = var.hosted_zone_id
  name            = "origin.${var.domain_name}"
  type            = "A"
  set_identifier  = each.key
  health_check_id = aws_route53_health_check.origin[each.key].id

  latency_routing_policy { region = each.key }

  alias {
    name                   = each.value.alb_dns_name
    zone_id                = each.value.alb_zone_id
    evaluate_target_health = true
  }
}

# write-origin.<domain>: follows the ARC routing control (failover PRIMARY/SECONDARY bound to recovery-control health checks).
resource "aws_route53_record" "write_origin" {
  provider        = aws.global
  for_each        = { for k, m in local.regions : k => { m = m, role = k == var.primary_region ? "PRIMARY" : "SECONDARY" } }
  zone_id         = var.hosted_zone_id
  name            = "write-origin.${var.domain_name}"
  type            = "A"
  set_identifier  = "write-${each.key}"
  health_check_id = aws_route53_health_check.write_primary[each.key].id

  failover_routing_policy { type = each.value.role }

  alias {
    name                   = each.value.m.alb_dns_name
    zone_id                = each.value.m.alb_zone_id
    evaluate_target_health = false
  }
}

resource "aws_route53_record" "apex" {
  provider = aws.global
  zone_id  = var.hosted_zone_id
  name     = var.domain_name
  type     = "A"
  alias {
    name                   = aws_cloudfront_distribution.edge.domain_name
    zone_id                = aws_cloudfront_distribution.edge.hosted_zone_id
    evaluate_target_health = false
  }
}

resource "aws_route53_record" "apex_v6" {
  provider = aws.global
  zone_id  = var.hosted_zone_id
  name     = var.domain_name
  type     = "AAAA"
  alias {
    name                   = aws_cloudfront_distribution.edge.domain_name
    zone_id                = aws_cloudfront_distribution.edge.hosted_zone_id
    evaluate_target_health = false
  }
}

# ---------------------------------------------------------------- edge-level alarms
resource "aws_cloudwatch_metric_alarm" "edge_5xx" {
  provider            = aws.global
  alarm_name          = "${local.prefix}-edge-5xx-rate"
  alarm_description   = "Error budget burn: CloudFront 5xx > 0.5% for 5 minutes (99.9% SLO)"
  namespace           = "AWS/CloudFront"
  metric_name         = "5xxErrorRate"
  dimensions          = { DistributionId = aws_cloudfront_distribution.edge.id, Region = "Global" }
  statistic           = "Average"
  period              = 60
  evaluation_periods  = 5
  threshold           = 0.5
  comparison_operator = "GreaterThanThreshold"
  alarm_actions       = var.alarm_sns_topic_arn == null ? [] : [var.alarm_sns_topic_arn]
}

resource "aws_cloudwatch_metric_alarm" "dynamodb_replication_lag" {
  count               = var.enable_secondary_region ? 1 : 0
  provider            = aws.primary
  alarm_name          = "${local.prefix}-dynamodb-replication-latency"
  alarm_description   = "Global table replication latency p99 > 5 s (stale window for disables/creates in the other region)"
  namespace           = "AWS/DynamoDB"
  metric_name         = "ReplicationLatency"
  dimensions          = { TableName = aws_dynamodb_table.mappings.name, ReceivingRegion = var.secondary_region }
  extended_statistic  = "p99"
  period              = 60
  evaluation_periods  = 5
  threshold           = 5000
  comparison_operator = "GreaterThanThreshold"
  alarm_actions       = var.alarm_sns_topic_arn == null ? [] : [var.alarm_sns_topic_arn]
}
