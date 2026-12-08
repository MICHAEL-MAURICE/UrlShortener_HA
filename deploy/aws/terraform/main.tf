locals {
  prefix = "${var.name}-${var.environment}"
  tags   = { Application = var.name, Environment = var.environment, ManagedBy = "terraform" }
  slots  = { (var.primary_region) = 0, (var.secondary_region) = 1 } # ID-allocator region slots (IdSpace.RegionSlots = 8)
  # Every regional stack, keyed by region name (one entry in single-region mode).
  regions = { for k, m in { (var.primary_region) = module.primary, (var.secondary_region) = try(module.secondary[0], null) } : k => m if m != null }
  region_names = concat([var.primary_region], var.enable_secondary_region ? [var.secondary_region] : [])
}

# ---------------------------------------------------------------- secrets (values set out of band)
resource "random_password" "edge_origin_secret" {
  length  = 48
  special = false
}

resource "aws_secretsmanager_secret" "edge_origin_secret" {
  provider = aws.primary
  name     = "${local.prefix}/edge-origin-secret"
  dynamic "replica" {
    for_each = var.enable_secondary_region ? [var.secondary_region] : []
    content { region = replica.value }
  }
}

resource "aws_secretsmanager_secret_version" "edge_origin_secret" {
  provider      = aws.primary
  secret_id     = aws_secretsmanager_secret.edge_origin_secret.id
  secret_string = random_password.edge_origin_secret.result
}

resource "aws_secretsmanager_secret" "visitor_hash_key" {
  provider = aws.primary
  name     = "${local.prefix}/visitor-hash-key"
  dynamic "replica" {
    for_each = var.enable_secondary_region ? [var.secondary_region] : []
    content { region = replica.value }
  }
}

# ---------------------------------------------------------------- regions
module "primary" {
  source    = "./modules/region"
  providers = { aws = aws.primary }

  name                    = local.prefix
  region                  = var.primary_region
  is_primary              = true
  region_slot             = local.slots[var.primary_region]
  vpc_cidr                = "10.10.0.0/16"
  images                  = var.images
  certificate_arn         = var.regional_certificate_arns[var.primary_region]
  dynamodb_table_name     = aws_dynamodb_table.mappings.name
  dynamodb_table_arn      = aws_dynamodb_table.mappings.arn
  aurora_global_id        = aws_rds_global_cluster.control.id
  public_base_url         = "https://${var.domain_name}"
  edge_secret_arn         = aws_secretsmanager_secret.edge_origin_secret.arn
  visitor_hash_secret_arn = aws_secretsmanager_secret.visitor_hash_key.arn
  edge_max_ttl_seconds    = var.edge_max_ttl_seconds
  cloudfront_distribution = aws_cloudfront_distribution.edge.id
  arc_routing_control_arn = aws_route53recoverycontrolconfig_routing_control.write_primary[var.primary_region].arn
  arc_cluster_endpoints   = [for e in aws_route53recoverycontrolconfig_cluster.arc.cluster_endpoints : "${e.endpoint}|${e.region}"]
  redirect_capacity       = var.redirect_capacity
  api_capacity            = var.api_capacity
  worker_capacity         = var.worker_capacity
  datastore_sizing        = var.datastore_sizing
  alarm_sns_topic_arn     = var.alarm_sns_topic_arn
}

module "secondary" {
  count     = var.enable_secondary_region ? 1 : 0
  source    = "./modules/region"
  providers = { aws = aws.secondary }

  name                    = local.prefix
  region                  = var.secondary_region
  is_primary              = false
  region_slot             = local.slots[var.secondary_region]
  vpc_cidr                = "10.20.0.0/16"
  images                  = var.images
  certificate_arn         = var.regional_certificate_arns[var.secondary_region]
  dynamodb_table_name     = aws_dynamodb_table.mappings.name
  dynamodb_table_arn      = replace(aws_dynamodb_table.mappings.arn, var.primary_region, var.secondary_region)
  aurora_global_id        = aws_rds_global_cluster.control.id
  public_base_url         = "https://${var.domain_name}"
  edge_secret_arn         = replace(aws_secretsmanager_secret.edge_origin_secret.arn, var.primary_region, var.secondary_region)
  visitor_hash_secret_arn = replace(aws_secretsmanager_secret.visitor_hash_key.arn, var.primary_region, var.secondary_region)
  edge_max_ttl_seconds    = var.edge_max_ttl_seconds
  cloudfront_distribution = aws_cloudfront_distribution.edge.id
  arc_routing_control_arn = aws_route53recoverycontrolconfig_routing_control.write_primary[var.secondary_region].arn
  arc_cluster_endpoints   = [for e in aws_route53recoverycontrolconfig_cluster.arc.cluster_endpoints : "${e.endpoint}|${e.region}"]
  redirect_capacity       = var.redirect_capacity
  api_capacity            = var.api_capacity
  datastore_sizing        = var.datastore_sizing
  worker_capacity         = { min = 1, max = var.worker_capacity.max } # stream invalidator always; analytics consumer only where the Aurora writer is
  alarm_sns_topic_arn     = var.alarm_sns_topic_arn

  depends_on = [module.primary] # Aurora secondary joins after the primary cluster exists
}
