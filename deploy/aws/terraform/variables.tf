variable "name" {
  type    = string
  default = "urlshortener"
}

variable "environment" {
  type    = string
  default = "prod"
}

variable "primary_region" {
  description = "Initial write-primary region (holds the write lease, Aurora writer, analytics workers)."
  type        = string
  default     = "us-east-1"
}

variable "enable_secondary_region" {
  description = "false = single-region deployment (no DynamoDB replica, no second ECS/Aurora/MSK stack). Failover then means restore, not promotion."
  type        = bool
  default     = true
}

variable "secondary_region" {
  type    = string
  default = "us-west-2"
}

variable "domain_name" {
  description = "Short domain served by CloudFront, e.g. sho.rt"
  type        = string
}

variable "hosted_zone_id" {
  description = "Route 53 public hosted zone for domain_name"
  type        = string
}

variable "cloudfront_certificate_arn" {
  description = "ACM certificate in us-east-1 for domain_name"
  type        = string
}

variable "regional_certificate_arns" {
  description = "ACM certificates for origin.<domain> / write-origin.<domain>, keyed by region"
  type        = map(string)
}

variable "images" {
  description = "Container images (multi-arch, pushed to ECR) for redirect, api, worker"
  type        = object({ redirect = string, api = string, worker = string })
}

variable "edge_max_ttl_seconds" {
  description = "Upper bound on shared caching of a 302 = maximum edge stale window after a disable"
  type        = number
  default     = 60
}

variable "redirect_capacity" {
  type    = object({ min = number, max = number })
  default = { min = 3, max = 60 }
}

variable "api_capacity" {
  type    = object({ min = number, max = number })
  default = { min = 2, max = 20 }
}

variable "worker_capacity" {
  type    = object({ min = number, max = number })
  default = { min = 2, max = 24 }
}

variable "datastore_sizing" {
  description = "Per-region datastore sizes. Defaults are the 100k-rps design (docs/capacity-and-cost.md §2); see §4.1 there for smaller representative sizes."
  type = object({
    cache_node_type       = string
    cache_shards          = number
    cache_replicas        = number
    aurora_instance_class = string
    msk_instance_type     = string
    msk_volume_gb         = number
  })
  default = {
    cache_node_type       = "cache.r7g.large"
    cache_shards          = 3
    cache_replicas        = 2
    aurora_instance_class = "db.r7g.2xlarge"
    msk_instance_type     = "kafka.m7g.large"
    msk_volume_gb         = 1000
  }
}

variable "alarm_sns_topic_arn" {
  description = "SNS topic for paging alarms"
  type        = string
  default     = null
}
